using ComChat.Services;
using ComChat.ViewModels.Pages;
using FFmpeg.AutoGen;
using System;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;
public partial class VideoCatcher : INavigableView<DataViewModel> {


    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }
    private WriteableBitmap writeableBitmap;


    private System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(64);
    private FFMPEGProcessService ffmpegService { get; set; }

    byte[] frameBuffer;
    byte[] frameReady;
    int totalBytes = 0;
    int bytesAwaitToEnd = 0;
    int offset = 0;
    int dispatcherEvents = 0;
    //bool frameConstructed = false;
    Queue<byte[]> receivedBuffers = new Queue<byte[]>();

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
        new Thread(() => {
            ffmpegService.StartProcess();
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }) { IsBackground = true }.Start();

        /* start frame render timer*/
        new Thread(() => {
            frameUpdateTimer.Start();
        }) { IsBackground = true }.Start();

        /*ffmpeg data receiver*/
        new Thread(() => {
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
        }) { IsBackground = true }.Start();

        frameUpdateTimer.Elapsed += delegate {


            //if (dispatcherEvents > 0) { dispatcherEvents--; return; }
            Dispatcher.Invoke(() => {
                //dispatcherEvents++;
                writeableBitmap.Lock();

                unsafe {
                    fixed (byte* sourcePtr = frameReady) {
                        IntPtr destPtr = writeableBitmap.BackBuffer;
                        int size = ffmpegService.frameSize;

                        // Более эффективная копировка через указатели
                        Buffer.MemoryCopy(sourcePtr, destPtr.ToPointer(), size, size);
                    }
                }

                writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, ffmpegService.outputWidth, ffmpegService.outputHeight));
                writeableBitmap.Unlock();

                debug.Text = $"framebuffer: {frameBuffer.Length / 1024.0f} kb; readed: {totalBytes / 1024.0f} kb, offset: {totalBytes}, events: {dispatcherEvents}";
            }, System.Windows.Threading.DispatcherPriority.Render);
        };

    }
    public void SnapWriteableBitmapToImageElement() {
        writeableBitmap = ffmpegService.MakeWriteableMipMap();
        imgs.Source = writeableBitmap;
    }
    public void BindQualityButtons() {
        btn_quality_1_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(1); expander_screen_quality.IsExpanded = false; };
        btn_quality_2_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(2); expander_screen_quality.IsExpanded = false; };
        btn_quality_4_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(4); expander_screen_quality.IsExpanded = false; };
        btn_quality_8_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(8); expander_screen_quality.IsExpanded = false; };
        btn_quality_16_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(16); expander_screen_quality.IsExpanded = false; };
        btn_quality_32_to_1.Click += (obj, args) => { ffmpegService.SelectQuality(32); expander_screen_quality.IsExpanded = false; };
    }

}