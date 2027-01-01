using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;

/// <summary>
/// UDP LAN Video: чтение видеопотока по UDP из LAN.
/// UdpLanVideoReceiver собирает фрагменты в закодированные H.264 пакеты
/// (Annex-B access units); LowLatencyH264Decoder декодирует их в новейший
/// BGR24-кадр; копия в WriteableBitmap выполняется на UI-потоке с
/// коалесингом через renderPending - как в Video Screen.
/// </summary>
public partial class UdpVideoPage : INavigableView<DataViewModel> {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }

    private UdpLanVideoReceiver? receiver;
    private LowLatencyH264Decoder? decoder;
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

    /// <summary>Запуск приёмника UDP LAN-потока и H.264 декодера.</summary>
    private void StartReceiver() {
        if (receiver != null) {
            return;
        }

        int port = ParsePort();
        var dec = new LowLatencyH264Decoder();
        dec.FrameReady = OnFrameReady;

        var rec = new UdpLanVideoReceiver();
        rec.PacketReceived += OnPacket;
        rec.PacketLost += OnPacketLost;

        decoder = dec;
        receiver = rec;
        try {
            rec.Start(port);
            dec.Start();
        }
        catch (Exception ex) {
            // Порт занят/недоступен: не роняем приложение, откатываем запуск.
            CrashLog.Write("udp page: start failed: " + ex);
            StopReceiver();
            debug.Text = "udp: start failed: " + ex.Message;
            return;
        }

        CrashLog.Write("udp page: receiver started port=" + port);
        debug.Text = "udp: listening port " + port;
    }

    /// <summary>Остановка приёмника и декодера.</summary>
    private void StopReceiver() {
        UdpLanVideoReceiver? rec = receiver;
        LowLatencyH264Decoder? dec = decoder;
        receiver = null;
        decoder = null;

        if (rec != null) {
            rec.PacketReceived -= OnPacket;
            rec.PacketLost -= OnPacketLost;
            rec.Dispose();
        }
        if (dec != null) {
            dec.FrameReady = null;
            dec.Dispose();
        }
    }

    /// <summary>Вызывается на потоке приёма: цельный закодированный H.264 пакет.</summary>
    private void OnPacket(UdpLanVideoPacket packet) {
        decoder?.Enqueue(packet.Data, packet.Length, packet.Keyframe, packet.CaptureTicks);
    }

    /// <summary>Вызывается на потоке приёма: фрагменты/пакет потеряны.</summary>
    private void OnPacketLost() {
        decoder?.NotifyLoss();
    }

    /// <summary>Вызывается на потоке декодера при появлении нового кадра.</summary>
    private void OnFrameReady() {
        // Коалесинг: пока один рендер висит в Dispatcher, новые кадры лишь
        // перезаписывают newest-буфер декодера - очередь обновлений не растёт.
        if (Interlocked.Exchange(ref renderPending, 1) != 0) {
            return;
        }
        try {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => {
                Volatile.Write(ref renderPending, 0);
                RenderLatestFrame();
            }));
        }
        catch {
            Volatile.Write(ref renderPending, 0);
        }
    }

    /// <summary>UI-поток: копия новейшего декодированного кадра в WriteableBitmap.</summary>
    private void RenderLatestFrame() {
        LowLatencyH264Decoder? dec = decoder;
        if (dec == null) {
            return;
        }
        if (!dec.TryGetFrameSize(out int width, out int height)) {
            return;
        }

        try {
            WriteableBitmap? bmp = writeableBitmap;
            if (bmp == null || bmp.PixelWidth != width || bmp.PixelHeight != height) {
                bmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
                writeableBitmap = bmp;
                udpScreen.Source = bmp;
            }

            bmp.Lock();
            bool copied;
            try {
                copied = dec.CopyLatestFrame(bmp.BackBuffer, bmp.BackBufferStride);
                if (copied) {
                    bmp.AddDirtyRect(new System.Windows.Int32Rect(0, 0, width, height));
                }
            }
            finally {
                bmp.Unlock();
            }

            if (copied) {
                Interlocked.Increment(ref renderedFrames);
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
            LowLatencyH264Decoder? dec = decoder;

            long packets = rec?.ReceivedPackets ?? 0;
            long lost = rec?.LostPackets ?? 0;
            long datagrams = rec?.ReceivedDatagrams ?? 0;
            long droppedDatagrams = rec?.DroppedDatagrams ?? 0;
            long decoded = dec?.DecodedFrames ?? 0;
            long decDropped = dec?.DroppedPackets ?? 0;
            int queued = dec?.QueuedPackets ?? 0;
            double pipelineMs = dec?.LastLatencyMs ?? 0;
            double decodeMs = dec?.LastDecodeMs ?? 0;
            bool running = rec?.IsRunning ?? false;

            debug.Text = $"udp: fps {fps}; packets {packets}; lost {lost}; dgram {datagrams}/{droppedDatagrams}; decoded {decoded}; decDropped {decDropped}; queue {queued}; pipeline {pipelineMs:F1} ms; decode {decodeMs:F1} ms; running {running}; port {ParsePort()}";
        }
        catch (Exception ex) {
            // Статистика не должна ронять приложение.
            CrashLog.Write("udp page stats: " + ex);
        }
    }
}
