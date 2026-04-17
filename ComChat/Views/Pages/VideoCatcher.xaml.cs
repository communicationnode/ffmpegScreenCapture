using ComChat.Resources;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using SixLabors.ImageSharp.Advanced;
using SixLabors.ImageSharp.PixelFormats;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Timers;
using System.Windows.Media.Imaging;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;
public partial class VideoCatcher : INavigableView<DataViewModel> {


    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }
    private WriteableBitmap writeableBitmap;

    private System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(12);
    private FFMPEGProcessService ffmpegService { get; set; }

    private byte[] frameBuffer;
    private byte[] frameReady;
    private int totalBytes = 0;
    private int bytesAwaitToEnd = 0;
    private int offset = 0;
    private int dispatcherEvents = 0;
    private bool frameFullRendered = true;
    private int fps = 0;
    private int kbPerSecond = 0;
    private Queue<byte[]> receivedBuffers = new Queue<byte[]>();

    private DateTime lastFrame = DateTime.Now;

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

        ffmpegService = new FFMPEGProcessService(1920, 1080);
        frameBuffer = new byte[ffmpegService.frameSize];
        frameReady = new byte[ffmpegService.frameSize];

        SnapWriteableBitmapToImageElement();


        /*ffmpeg start process*/
        new Thread(StartFfmpegProcess) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();

        /* start frame render timer*/
        new Thread(StartFrameRenderTimer) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();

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

    private void StartFfmpegProcess() {
        ffmpegService.StartProcess();
        //Thread.CurrentThread.Priority = ThreadPriority.Highest;
    }

    private void StartFrameRenderTimer() {
        frameUpdateTimer.Start();
    }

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
            if (dispatcherEvents > 0) { dispatcherEvents--; return; }

            if (!frameFullRendered) { return; }

            frameFullRendered = false;

            ReadOnlyMemory<byte> jpeg = JpegConverter.Bgr24ToJpegWithImageSharp(out long jpegBufferLength, frameReady.ToArray(), ffmpegService.outputWidth, ffmpegService.outputHeight, 99 / ffmpegService.frameQuality).AsMemory();
            uint jpegSize = (uint)jpegBufferLength;

            Dispatcher.BeginInvoke(() => {
                dispatcherEvents++;

                unsafe {
                    using SixLabors.ImageSharp.Image<Rgb24> image = SixLabors.ImageSharp.Image.Load<Rgb24>(jpeg.Span.Slice(0,(int)jpegBufferLength));
                    writeableBitmap.Lock();
                    //try {
                    byte* destPtr = (byte*)writeableBitmap.BackBuffer.ToPointer();
                    int stride = writeableBitmap.BackBufferStride;
                    int width = ffmpegService.outputWidth;
                    int height = ffmpegService.outputHeight;
                    int rowSize = width * 3;

                    for (ushort y = 0; y < height; y++) {
                        ReadOnlySpan<Rgb24> row = image.DangerousGetPixelRowMemory(y).Span;
                        byte* destRow = destPtr + y * stride;

                        fixed (Rgb24* srcRow = row) {
                            byte* srcPtr = (byte*)srcRow;

                            for (ushort x = 0; x < width; x++) {
                                int srcOffset = x * 3;
                                int destOffset = x * 3;

                                destRow[destOffset] = srcPtr[srcOffset + 2];     // R to B
                                destRow[destOffset + 1] = srcPtr[srcOffset + 1]; // G to G
                                destRow[destOffset + 2] = srcPtr[srcOffset];     // B to R
                            }
                        }
                    }

                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
                    //}
                    //finally {
                    writeableBitmap.Unlock();
                    //}

                }


                /*debug.Text = $"framebuffer: {frameBuffer.Length / 1024.0f} kb; readed: {totalBytes / 1024.0f} kb, offset: {totalBytes}, events: {dispatcherEvents}, compressed: {jpegSize / 1024.0f} Kb";*/
                debug.Text = $"framebuffer: {frameBuffer.Length / 1024.0f} kb; events: {dispatcherEvents}; compressed: {jpegSize / 1024.0f} Kb";
                frameFullRendered = true;
            }, System.Windows.Threading.DispatcherPriority.Render);
        }
    }

}