using System;
using System.IO;
using System.Threading;
using System.Timers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ComChat.Resources;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;

/// <summary>
/// Логика взаимодействия для ScreenTranslation.xaml
/// Jpeg Screen: оптимизированный пайплайн raw -> JPEG -> вывод кадра.
/// </summary>
public partial class ScreenTranslation : INavigableView<DataViewModel> {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }

    private FFMPEGProcessService ffmpegService = null!;

    private WriteableBitmap writeableBitmap = null!;

    private byte[] frameBuffer = Array.Empty<byte>(); // сборка кадра из чанков
    private byte[] frameReady = Array.Empty<byte>();  // стабильная копия собранного кадра
    private int offset = 0;

    // Версии кадра: продюсер инкрементирует при готовности,
    // консьюмер рендерит только реально пришедшие кадры.
    private int frameVersion = 0;
    private int lastRenderedVersion = -1;

    private DateTime lastFrameDateTime = DateTime.Now;
    private float webrate = 0;
    private float webratePerSeconds = 0;
    private int fps = 0;
    private int fpsPerSeconds = 0;
    private int dispatcherEvents = 0;
    private bool frameFullRendered = true;

    private readonly System.Timers.Timer frameUpdateTimer = new System.Timers.Timer(12);


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public ScreenTranslation(DataViewModel viewModel) {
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

        /*ffmpeg data receiver*/
        ffmpegService.OnStreamDataReceived += ReceiveChunk;

        /*ffmpeg start process*/
        new Thread(StartFfmpegProcess) { IsBackground = true, Priority = ThreadPriority.Lowest }.Start();

        /*elapse image render*/
        frameUpdateTimer.Elapsed += RenderImageFrame;
        frameUpdateTimer.Start();
    }

    private void ReceiveChunk(Memory<byte> data) {
        unchecked {
            // Копирование чанка напрямую в буфер кадра: без ToArray() и
            // без потерь байтов, пересёкших границу кадра.
            int copyCount = Math.Min(frameBuffer.Length - offset, data.Length);
            data.Span.Slice(0, copyCount).CopyTo(frameBuffer.AsSpan(offset, copyCount));
            offset += copyCount;
            data = data.Slice(copyCount);

            while (offset == frameBuffer.Length) {
                // Кадр собран - отдаём стабильную копию и повышаем версию.
                Buffer.BlockCopy(frameBuffer, 0, frameReady, 0, frameBuffer.Length);
                Interlocked.Increment(ref frameVersion);
                offset = 0;

                if (data.IsEmpty) {
                    break;
                }

                // Остаток чанка начинает следующий кадр.
                copyCount = Math.Min(frameBuffer.Length, data.Length);
                data.Span.Slice(0, copyCount).CopyTo(frameBuffer.AsSpan(0, copyCount));
                data = data.Slice(copyCount);
                offset = copyCount;
            }
        }
    }

    private void StartFfmpegProcess() => ffmpegService.StartProcess();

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

            // Рендерим только кадры, которые реально пришли из ffmpeg.
            if (Volatile.Read(ref frameVersion) == lastRenderedVersion) { return; }

            // safe checker
            if (dispatcherEvents > 1) { dispatcherEvents--; return; }
            if (!frameFullRendered) { return; }

            lastRenderedVersion = Volatile.Read(ref frameVersion);

            // main render bool
            frameFullRendered = false;

            // jpeg create: ноль аллокаций, буфер переиспользуется
            Memory<byte> jpeg = JpegConverter.Bgr24ToJpeg(frameReady, ffmpegService.outputWidth, ffmpegService.outputHeight, 99 / ffmpegService.frameQuality);
            uint jpegSize = (uint)jpeg.Length;

            // render image as frame
            Dispatcher.BeginInvoke(() => {
                dispatcherEvents++;

                try {
                    // Нативный WIC-декод JPEG и конвертация в Bgr24
                    // без managed-пиксельных циклов.
                    using MemoryStream jpegStream = new MemoryStream(JpegConverter.JpegBuffer, 0, jpeg.Length);
                    JpegBitmapDecoder decoder = new JpegBitmapDecoder(jpegStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapSource converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgr24, null, 0);

                    writeableBitmap.Lock();
                    converted.CopyPixels(new Int32Rect(0, 0, ffmpegService.outputWidth, ffmpegService.outputHeight), writeableBitmap.BackBuffer, writeableBitmap.BackBufferStride * ffmpegService.outputHeight, writeableBitmap.BackBufferStride);
                    writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, ffmpegService.outputWidth, ffmpegService.outputHeight));
                    writeableBitmap.Unlock();
                }
                finally {
                    debug.Text = $"framebuffer: {Math.Round(frameBuffer.Length / SizeConst.MB, 2)} mb; fps: {fpsPerSeconds}; events: {dispatcherEvents}; frame: {Math.Round(jpegSize / SizeConst.MB, 2)} mb; webrate: {Math.Round(webratePerSeconds / SizeConst.MB, 2)} mb/s";
                    frameFullRendered = true;
                    fps++;
                    webrate += jpegSize;
                }
            }, DispatcherPriority.Render);
        }
    }

}