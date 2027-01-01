using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ComChat.Services;
using ComChat.ViewModels.Pages;
using Wpf.Ui.Abstractions.Controls;

namespace ComChat.Views.Pages;

/// <summary>
/// Video Screen: zero-latency H.264 пайплайн.
/// Захват (gdigrab) -> H.264 энкодер -> Annex-B пакеты -> LowLatencyH264Decoder
/// (без демуксера/часов/буфера воспроизведения) -> новейший кадр в double-buffer
/// -> WriteableBitmap на каждом тике рендера WPF. FFME не используется.
/// </summary>
public partial class VideoCatcher : INavigableView<DataViewModel> {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    public DataViewModel ViewModel { get; }

    private FFMPEGProcessService? ffmpegService;
    private LowLatencyH264Decoder? decoder;

    // UDP LAN раздача закодированного потока (свой протокол, страница UDP Video).
    private UdpLanVideoPublisher? udpPublisher;

    // Доп. LAN-трансляция MPEG-TS/UDP для VLC (разрешение из настроек).
    private readonly LanStreamSettings lanSettings;
    private LanMpegTsPublisher? vlcPublisher;
    private int streamWidth;
    private int streamHeight;

    private WriteableBitmap? writeableBitmap;

    // счётчик отрисованных в GUI кадров для строки статистики
    private long renderedFrames;

    // база для расчёта битрейта (байты на предыдущем отсчёте)
    private long lastTotalBytes;

    // база для расчёта частоты кадров продюсера (кадры на предыдущем отсчёте)
    private long lastEncodedFrames;

    // Текущее качество видеовывода: активная кнопка меню "Качество" - индекс
    // пресета разрешения (FFMPEGProcessService.QualityPresets).
    // Пункты идут от лучшего к худшему: 1080p ... 144p.
    private System.Windows.Controls.Button? activeQualityButton;
    private int currentQuality = 0;

    // Защита от параллельных рестартов: клик во время рестарта игнорируется.
    private bool _restarting;

    // Копирование кадра в bitmap уже поставлено в очередь Dispatcher (коалесинг).
    private int renderPending;


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public VideoCatcher(DataViewModel viewModel, LanStreamSettings lanSettings) {
        ViewModel = viewModel;
        this.lanSettings = lanSettings;
        DataContext = this;
        InitializeComponent();
        lanSettings.Changed += OnLanSettingsChanged;
        Start();
    }


    // --------------------------------------------------------------
    // Methods
    // --------------------------------------------------------------
    private void Start() {
        BindQualityButtons();

        /* обновление статистики раз в секунду: строка ЗАМЕНЯЕТСЯ (не добавляется),
           по аналогии с отладкой на странице Jpeg Screen (fps / кадр / битрейт). */
        DispatcherTimer statsTimer = new DispatcherTimer {
            Interval = TimeSpan.FromSeconds(1)
        };
        statsTimer.Tick += (obj, args) => UpdateStats();
        statsTimer.Start();

        FFMPEGProcessService.QualityPreset initialPreset = FFMPEGProcessService.QualityPresets[currentQuality];
        StartVideoStream(initialPreset);
    }

    /// <summary>
    /// Запуск low-latency пайплайна: сервис захвата/кодирования + декодер.
    /// Никакого пре-буфера и ожидания пробинга - первый кадр идёт сразу.
    /// </summary>
    private void StartVideoStream(FFMPEGProcessService.QualityPreset preset) {
        CrashLog.Write($"video: start pipeline {preset.Label} ({preset.Width}x{preset.Height}) crf={preset.Crf}");

        var service = new FFMPEGProcessService(FFmpegMode.H264, preset.Width, preset.Height);
        service.SelectResolution(preset.Width, preset.Height, preset.Crf);
        streamWidth = preset.Width;
        streamHeight = preset.Height;

        var dec = new LowLatencyH264Decoder();

        // UDP LAN раздача: закодированные H.264 пакеты (Annex-B) уходят в LAN
        // фрагментами по MTU сразу после энкодера, без ожидания рендера в GUI.
        var udp = new UdpLanVideoPublisher();
        udp.Start(UdpBroadcastAddress, UdpVideoPort);

        // Доп. LAN-трансляция для VLC (MPEG-TS/UDP), если разрешена в настройках.
        StartVlcPublisher();

        // Пакеты энкодера (Annex-B) напрямую в локальный декодер (минуя
        // муксер/FFME), в UDP-отправитель своего протокола и в MPEG-TS для VLC.
        service.OnH264Packet = (data, length, keyframe, captureTicks) => {
            dec.Enqueue(data, length, keyframe, captureTicks);
            udp.Publish(data, length, keyframe, captureTicks);
            vlcPublisher?.Publish(data, length, keyframe, captureTicks);
        };

        // Событийный рендер: как только декодер опубликовал новейший кадр,
        // сразу ставим копирование в WriteableBitmap на UI-поток (Render priority).
        // Коалесинг: пока в Dispatcher висит один рендер, новые кадры лишь
        // перезаписывают latest-frame буфер - очередь обновлений не растёт.
        dec.FrameReady = OnFrameReady;

        ffmpegService = service;
        decoder = dec;
        udpPublisher = udp;

        dec.Start();
        service.StartProcess();
    }

    // Адрес и порт LAN-раздачи видеопотока (broadcast внутри подсети).
    private const string UdpBroadcastAddress = "255.255.255.255";
    private const int UdpVideoPort = 41999;

    /// <summary>Запуск доп. MPEG-TS/UDP трансляции для VLC, если разрешена в настройках.</summary>
    private void StartVlcPublisher() {
        if (vlcPublisher != null || !lanSettings.VlcStreamEnabled) {
            return;
        }
        LanMpegTsPublisher? pub = null;
        try {
            List<System.Net.IPEndPoint> endpoints = lanSettings.ResolveVlcEndpoints();
            if (endpoints.Count == 0) {
                return;
            }
            pub = new LanMpegTsPublisher();
            pub.Start(endpoints, streamWidth, streamHeight, FFMPEGProcessService.H264CaptureFps);
            vlcPublisher = pub;
            CrashLog.Write($"vlc ts: started [{string.Join(", ", endpoints)}] {streamWidth}x{streamHeight}");
        }
        catch (Exception ex) {
            pub?.Dispose();
            CrashLog.Write("vlc ts start: " + ex);
            debug.Text = "vlc ts start error: " + ex.Message;
        }
    }

    private void StopVlcPublisher() {
        LanMpegTsPublisher? pub = vlcPublisher;
        vlcPublisher = null;
        pub?.Dispose();
    }

    /// <summary>Настройка LAN-трансляции переключена в Settings.</summary>
    private void OnLanSettingsChanged() {
        try {
            // Полная пересборка: могли смениться адрес/порт назначения.
            StopVlcPublisher();
            if (lanSettings.VlcStreamEnabled) {
                StartVlcPublisher();
            }
        }
        catch (Exception ex) {
            CrashLog.Write("lan settings changed: " + ex);
        }
    }

    /// <summary>Вызывается на потоке декодера при появлении нового кадра.</summary>
    private void OnFrameReady() {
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

    /// <summary>Полная остановка пайплайна (порядок важен: сначала продюсер).</summary>
    private void StopVideoStream() {
        FFMPEGProcessService? service = ffmpegService;
        LowLatencyH264Decoder? dec = decoder;
        UdpLanVideoPublisher? udp = udpPublisher;
        ffmpegService = null;
        decoder = null;
        udpPublisher = null;

        if (service != null) {
            service.StopProcess();      // дожидаемся потока захвата
            service.OnH264Packet = null;
        }
        if (udp != null) {
            udp.Dispose();              // дожидаемся отправителя, закрываем сокет
        }
        StopVlcPublisher();             // MPEG-TS для VLC
        if (dec != null) {
            dec.FrameReady = null;
            dec.Dispose();              // дожидаемся потока декодера, освобождаем нативное
        }
    }

    private void RestartVideoStream(FFMPEGProcessService.QualityPreset preset) {
        StopVideoStream();
        StartVideoStream(preset);
    }

    /// <summary>
    /// UI-поток: забираем новейший декодированный кадр в WriteableBitmap.
    /// Если нового кадра нет - ничего не делаем.
    /// </summary>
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
                videoScreen.Source = bmp;
            }

            bmp.Lock();
            bool copied;
            try {
                copied = dec.CopyLatestFrame(bmp.BackBuffer, bmp.BackBufferStride);
                if (copied) {
                    bmp.AddDirtyRect(new Int32Rect(0, 0, width, height));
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
            CrashLog.Write("render: " + ex);
        }
    }

    private void UpdateStats() {
        try {
            int fps = (int)Interlocked.Exchange(ref renderedFrames, 0);

            FFMPEGProcessService? service = ffmpegService;
            LowLatencyH264Decoder? dec = decoder;

            long total = service?.TotalEncodedBytes ?? 0;
            long delta = total - lastTotalBytes;
            lastTotalBytes = total;
            double bitrateMbps = delta * 8.0 / 1_000_000.0;
            double frameKb = (service?.LastFrameBytes ?? 0) / 1024.0;

            long encFrames = service?.EncodedFrames ?? 0;
            long encDelta = encFrames - lastEncodedFrames;
            lastEncodedFrames = encFrames;

            FFMPEGProcessService.QualityPreset preset = FFMPEGProcessService.QualityPresets[currentQuality];
            string encoder = service?.ActiveEncoder ?? "none";
            long dropped = dec?.DroppedPackets ?? 0;
            int queued = dec?.QueuedPackets ?? 0;
            double pipelineMs = dec?.LastLatencyMs ?? 0;
            double decodeMs = dec?.LastDecodeMs ?? 0;
            long maxGap = service?.MaxCaptureGapMs ?? 0;
            long avgGap = service?.AvgCaptureGapMs ?? 0;

            UdpLanVideoPublisher? udp = udpPublisher;
            long udpSent = udp?.SentPackets ?? 0;
            long udpDropped = udp?.DroppedPackets ?? 0;

            LanMpegTsPublisher? vlc = vlcPublisher;
            string vlcState = vlc == null ? "off" : $"on {vlc.Packets} pkts {vlc.Datagrams} dgram err {vlc.Errors}";

            debug.Text = $"fps: {fps}; encFps: {encDelta}; frame: {frameKb:F1} kb; bitrate: {bitrateMbps:F2} Mbps; capture: avg {avgGap}ms / max {maxGap}ms; pipeline: {pipelineMs:F1} ms; decode: {decodeMs:F1} ms; queue: {queued}; dropped: {dropped}; udp: sent {udpSent} pkts dropped {udpDropped}; vlc: {vlcState}; encoder: {encoder}; quality: {preset.Label} ({preset.Width}x{preset.Height})";
        }
        catch (Exception ex) {
            // Статистика не должна ронять приложение (гонка с рестартом пайплайна).
            CrashLog.Write("stats timer: " + ex);
        }
    }

    // Пункты меню "Качество" указывают качество видеовывода от лучшего к худшему:
    // 1080p ... 144p (разрешение + CRF из FFMPEGProcessService.QualityPresets).
    // Активный пункт подсвечивается.
    private void BindQualityButtons() {
        Bind(btn_quality_1080p, 0);
        Bind(btn_quality_720p, 1);
        Bind(btn_quality_480p, 2);
        Bind(btn_quality_360p, 3);
        Bind(btn_quality_240p, 4);
        Bind(btn_quality_144p, 5);

        // Качество по умолчанию - 1080p (лучшее); подсветить активный пункт.
        HighlightQualityButton(btn_quality_1080p);
    }

    private void Bind(System.Windows.Controls.Button button, int presetIndex) {
        button.Click += (obj, args) => {
            if (_restarting) {
                return;
            }
            _restarting = true;
            try {
                currentQuality = presetIndex;
                HighlightQualityButton(button);
                FFMPEGProcessService.QualityPreset preset = FFMPEGProcessService.QualityPresets[presetIndex];
                expander_screen_quality.IsExpanded = false;
                RestartVideoStream(preset);
            }
            catch (Exception ex) {
                // Ошибка рестарта не должна ронять приложение.
                CrashLog.Write("quality click: " + ex);
                debug.Text = "quality error: " + ex.Message;
            }
            finally {
                _restarting = false;
            }
        };
    }

    private void HighlightQualityButton(System.Windows.Controls.Button button) {
        if (activeQualityButton != null) {
            activeQualityButton.BorderBrush = Brushes.Transparent;
            activeQualityButton.BorderThickness = new System.Windows.Thickness(0);
        }
        activeQualityButton = button;
        button.BorderBrush = new SolidColorBrush(
            Color.FromRgb(0x00, 0x78, 0xD4));
        button.BorderThickness = new System.Windows.Thickness(2);
    }
}
