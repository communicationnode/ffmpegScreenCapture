using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;

/// <summary>
/// UDP LAN Video: чтение видеопотока по UDP из LAN.
/// UdpLanVideoReceiver собирает сегменты кадров (MemoryPack-заголовки) и
/// отдаёт цельные BGR24-кадры; Newest-кадр копируется в WriteableBitmap
/// на тике рендера WPF (коалесинг через renderPending).
/// </summary>
public partial class UdpVideoPage : INavigableView<DataViewModel> {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }

    private UdpLanVideoReceiver? receiver;
    private WriteableBitmap? writeableBitmap;

    // счётчик отрисованных в GUI кадров для строки статистики
    private long renderedFrames;

    // Копирование кадра в bitmap уже поставлено в очередь Dispatcher (коалесинг).
    private int renderPending;

    private DispatcherTimer statsTimer = null!;


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public UdpVideoPage(DataViewModel viewModel) {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();

        btn_start.Click += (obj, args) => StartReceiver();
        btn_stop.Click += (obj, args) => StopReceiver();

        statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        statsTimer.Tick += (obj, args) => UpdateStats();

        // При показе страницы приёмник запускается, при уходе - останавливается.
        Loaded += (obj, args) => {
            statsTimer.Start();
            if (receiver == null) {
                StartReceiver();
            }
        };
        Unloaded += (obj, args) => {
            statsTimer.Stop();
            StopReceiver();
        };
    }


    // --------------------------------------------------------------
    // Methods
    // --------------------------------------------------------------
    private int ParsePort() {
        int port;
        if (!int.TryParse(txt_port.Text.Trim(), out port) || port <= 0 || port > 65535) {
            port = 41999;
        }
        return port;
    }

    /// <summary>Запуск приёмника UDP LAN-потока на порту из поля Port.</summary>
    private void StartReceiver() {
        if (receiver != null) {
            return;
        }

        int port = ParsePort();
        var rec = new UdpLanVideoReceiver();
        rec.FrameReceived += OnFrame;
        rec.Start(port);
        receiver = rec;

        CrashLog.Write("udp page: receiver started port=" + port);
        debug.Text = "udp: listening port " + port;
    }

    /// <summary>Остановка приёмника (отписка + закрытие сокета/потока).</summary>
    private void StopReceiver() {
        UdpLanVideoReceiver? rec = receiver;
        receiver = null;
        if (rec != null) {
            rec.FrameReceived -= OnFrame;
            rec.Dispose();
        }
    }

    /// <summary>Вызывается на потоке приёма при появлении цельного кадра.</summary>
    private void OnFrame(UdpLanVideoFrame frame) {
        // Коалесинг: пока один рендер висит в Dispatcher, новые кадры лишь
        // перезаписывают expectation - очередь обновлений не растёт.
        if (Interlocked.Exchange(ref renderPending, 1) != 0) {
            return;
        }
        try {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => {
                Volatile.Write(ref renderPending, 0);
                RenderFrame(frame);
            }));
        }
        catch {
            Volatile.Write(ref renderPending, 0);
        }
    }

    /// <summary>Копия newest-кадра BGR24 в WriteableBitmap (UI-поток).</summary>
    private unsafe void RenderFrame(UdpLanVideoFrame frame) {
        try {
            int width = frame.Width;
            int height = frame.Height;
            if (width <= 0 || height <= 0) {
                return;
            }

            WriteableBitmap? bmp = writeableBitmap;
            if (bmp == null || bmp.PixelWidth != width || bmp.PixelHeight != height) {
                bmp = new WriteableBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null);
                writeableBitmap = bmp;
                udpScreen.Source = bmp;
            }

            bmp.Lock();
            try {
                int rowBytes = width * 3;
                byte* dst = (byte*)bmp.BackBuffer;
                int stride = bmp.BackBufferStride;
                fixed (byte* src = frame.Bgr) {
                    for (int y = 0; y < height; y++) {
                        Buffer.MemoryCopy(src + (long)y * rowBytes, dst + (long)y * stride, rowBytes, rowBytes);
                    }
                }
                bmp.AddDirtyRect(new System.Windows.Int32Rect(0, 0, width, height));
                Interlocked.Increment(ref renderedFrames);
            }
            finally {
                bmp.Unlock();
            }
        }
        catch (Exception ex) {
            CrashLog.Write("udp page render: " + ex);
        }
    }

    private void UpdateStats() {
        try {
            int fps = (int)Interlocked.Exchange(ref renderedFrames, 0);
            UdpLanVideoReceiver? rec = receiver;
            long received = rec?.ReceivedFrames ?? 0;
            long lost = rec?.LostFrames ?? 0;
            bool running = rec?.IsRunning ?? false;

            debug.Text = $"udp: fps {fps}; received {received}; lost {lost}; running {running}; port {ParsePort()}";
        }
        catch (Exception ex) {
            // Статистика не должна ронять приложение.
            CrashLog.Write("udp page stats: " + ex);
        }
    }
}