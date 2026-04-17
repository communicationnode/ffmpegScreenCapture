using System.Timers;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using Wpf.Ui.Abstractions.Controls;
using System.Windows.Media.Imaging;
using SixLabors.ImageSharp.Advanced;
using System.Runtime.CompilerServices;
using SixLabors.ImageSharp.PixelFormats;
using ComChat.Resources;

namespace ComChat.Views.Pages;
public partial class VideoCatcher : INavigableView<DataViewModel> {


    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }

    private WriteableBitmap writeableBitmap;
    private System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(23);

    private readonly Queue<byte[]> receivedBuffers = new Queue<byte[]>();

    private FFMPEGProcessService ffmpegService { get; set; }
    private DateTime lastFrameDateTime = DateTime.Now;

    private byte[] frameBuffer;
    private byte[] frameReady;
    private float webrate = 0;
    private float webratePerSeconds = 0;
    private int bytesAwaitToEnd = 0;
    private int totalBytes = 0;
    private int offset = 0;
    private int fps = 0;
    private int fpsPerSeconds = 0;
    private int dispatcherEvents = 0;
    private bool frameFullRendered = true;


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public VideoCatcher(DataViewModel viewModel) {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
        Start();
    }


    // --------------------------------------------------------------
    // Methods
    // --------------------------------------------------------------
    private void Start() {
        BindQualityButtons();

        ffmpegService = new FFMPEGProcessService(FFmpegMode.RawVideo, 1600, 900);
        frameBuffer = new byte[ffmpegService.frameSize];
        frameReady = new byte[ffmpegService.frameSize];

        SnapWriteableBitmapToImageElement();


        /*ffmpeg start process*/
        new Thread(StartFfmpegProcess) { IsBackground = true, Priority = ThreadPriority.Lowest }.Start();

        /* start frame render timer*/
        new Thread(StartFrameRenderTimer) { IsBackground = true, Priority = ThreadPriority.Lowest }.Start();

        /*ffmpeg data receiver*/
        new Thread(ReceiveFfmpegData) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();

        /*elapse image render*/
        frameUpdateTimer.Elapsed += RenderImageFrame;

    }



    [SkipLocalsInit]
    private void ReceiveFfmpegData() {
        unchecked {
            ffmpegService.OnStreamDataReceived += (readedBytes, data) => {

                int bytesToCopy = Math.Min(readedBytes, data.Length);
                totalBytes += readedBytes;

                bytesAwaitToEnd = frameBuffer.Length - totalBytes;
                int copyCount = Math.Min(bytesAwaitToEnd, data.Length);

                Buffer.BlockCopy(data.ToArray(), 0, frameBuffer, offset, copyCount);
                offset += copyCount;

                if (bytesAwaitToEnd == 0 || totalBytes > ffmpegService.frameSize) {
                    Buffer.BlockCopy(frameBuffer, 0, frameReady, 0, totalBytes);
                    totalBytes = 0;
                    offset = 0;
                }

            };
        }
    }

    private void StartFfmpegProcess() => ffmpegService.StartProcess();

    private void StartFrameRenderTimer() => frameUpdateTimer.Start();

    private void SnapWriteableBitmapToImageElement() {
        writeableBitmap = ffmpegService.MakeWriteableMipMap();
        imgs.Source = writeableBitmap;
    }

    private void BindQualityButtons() {
        btn_quality_1_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(1); expander_screen_quality.IsExpanded = false; };
        btn_quality_2_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(2); expander_screen_quality.IsExpanded = false; };
        btn_quality_4_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(4); expander_screen_quality.IsExpanded = false; };
        btn_quality_8_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(8); expander_screen_quality.IsExpanded = false; };
        btn_quality_16_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(16); expander_screen_quality.IsExpanded = false; };
        btn_quality_32_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(32); expander_screen_quality.IsExpanded = false; };
    }

    [SkipLocalsInit]
    private void RenderImageFrame(object? obj, ElapsedEventArgs args) {
        unchecked {

            // second changes status
            if ((DateTime.Now - lastFrameDateTime).Seconds > 1) {
                lastFrameDateTime = DateTime.Now;
                fpsPerSeconds = fps;
                fps = 0;
                webratePerSeconds = webrate;
                webrate = 0;
            }

            // safe checker
            if (dispatcherEvents > 1) { dispatcherEvents--; return; }
            if (!frameFullRendered) { return; }

            // main render bool
            frameFullRendered = false;

            // jpeg create
            ReadOnlyMemory<byte> jpeg = JpegConverter.Bgr24ToJpegWithImageSharp(out long jpegBufferLength, frameReady.ToArray(), ffmpegService.outputWidth, ffmpegService.outputHeight, 99 / ffmpegService.frameQuality).AsMemory();
            uint jpegSize = (uint)jpegBufferLength;

            // render image as frame
            Dispatcher.BeginInvoke(() => {
                dispatcherEvents++;

                unsafe {
                    using SixLabors.ImageSharp.Image<Rgb24> image = SixLabors.ImageSharp.Image.Load<Rgb24>(jpeg.Span.Slice(0, (int)jpegBufferLength));
                    writeableBitmap.Lock();

                    byte* destPtr = (byte*)writeableBitmap.BackBuffer.ToPointer();
                    int stride = writeableBitmap.BackBufferStride;
                    int width = ffmpegService.outputWidth;
                    int height = ffmpegService.outputHeight;
                    int rowSize = width << 3;

                    for (ushort y = 0; y < height; y++) {
                        ReadOnlySpan<Rgb24> row = image.DangerousGetPixelRowMemory(y).Span;
                        byte* destRow = destPtr + y * stride;

                        fixed (Rgb24* srcRow = row) {
                            byte* srcPtr = (byte*)srcRow;

                            for (ushort x = 0; x < width; x++) {

                                ushort offset = (ushort)((x << 1) + x);
 
                                destRow[offset] = srcPtr[offset + 2];     // R to B
                                destRow[offset + 1] = srcPtr[offset + 1]; // G to G
                                destRow[offset + 2] = srcPtr[offset];     // B to R
                            }
                        }
                    }

                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
                    writeableBitmap.Unlock();

                }

                debug.Text = $"framebuffer: {Math.Round(frameBuffer.Length / SizeConst.MB, 2)} mb; fps: {fpsPerSeconds}; events: {dispatcherEvents}; frame: {Math.Round(jpegSize / SizeConst.MB, 2)} mb; webrate: {Math.Round(webratePerSeconds / SizeConst.MB, 2)} mb/s";
                frameFullRendered = true;
                fps++; 
                webrate += jpegSize;

            }, System.Windows.Threading.DispatcherPriority.Render);
        }
    }

}