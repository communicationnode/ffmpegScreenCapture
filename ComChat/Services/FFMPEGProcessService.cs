using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FFmpeg.AutoGen;

namespace ComChat.Services;

internal enum FFmpegMode {
    RawVideo = 0,
    H264 = 1
}

/// <summary>
/// Захват экрана и кодирование полностью внутри процесса через FFmpeg.AutoGen
/// (без внешнего ffmpeg.exe). Захват - gdigrab (avdevice), декод BMP,
/// конвертация sws_scale, кодирование H.264 (avcodec).
/// RawVideo: кадры RGB24 выдаются в OnStreamDataReceived.
/// H264: каждый закодированный Annex-B пакет сразу отдаётся в OnH264Packet
/// (без муксера, очередей и буферизации): потребитель декодирует его
/// и показывает новейший кадр.
/// </summary>
internal sealed class FFMPEGProcessService {

    // --------------------------------------------------------------
    // Variables
    // --------------------------------------------------------------
    private readonly FFmpegMode ffmpegMode;

    private Thread? captureThread;
    private CancellationTokenSource? cts;

    private static bool devicesRegistered;

    // Частота захвата: для H.264 берём удвоенную частоту против 30 fps -
    // меньше фазовая задержка между изменением экрана и попаданием кадра в GUI.
    public const int H264CaptureFps = 60;
    private const int RawCaptureFps = 30;

    // process parameters
    public int outputWidth { get; private set; }
    public int outputHeight { get; private set; }

    // frame
    public int frameSize { get; private set; }

    // frame parameters
    public int frameQuality { get; private set; } = 1;

    // CRF кодирования H.264. Задаётся пресетами разрешения (SelectResolution).
    private int crf = 20;

    /// <summary>Пресет качества видеовывода: подпись, разрешение и CRF.</summary>
    public readonly record struct QualityPreset(string Label, int Width, int Height, int Crf);

    /// <summary>Режимы «Качество» в Video Screen: от лучшего к худшему.
    /// 240p = 432x240 (не 426x240): ширина кратна 16 - nvenc кодирует без
    /// обрезки, nvenc кодирует без проблем (426 ломал декодер).</summary>
    public static readonly QualityPreset[] QualityPresets = {
        new QualityPreset("1080p", 1920, 1080, 20),
        new QualityPreset("720p",  1280,  720, 23),
        new QualityPreset("480p",   854,  480, 26),
        new QualityPreset("360p",   640,  360, 28),
        new QualityPreset("240p",   432,  240, 30),
        new QualityPreset("144p",   256,  144, 32),
    };

    // --------------------------------------------------------------
    // Latency control (минимальная задержка видеовывода)
    // --------------------------------------------------------------

    // Объём закодированных данных - для расчёта битрейта в отладке.
    private long _totalEncodedBytes;
    private long _lastFrameBytes;

    // Число закодированных кадров - для расчёта частоты кадров продюсера.
    private long _encodedFrames;

    // DIAG: дамп первых кадров (0 = не дамплено, 1 = дамплено).
    private int _dumpCount;

    // Межкадровые промежутки захвата (ms): макс и сумма/число - диагностика
    // нерегулярности gdigrab (нестабильная скорость выдачи кадров).
    private long _maxCaptureGapMs;
    private long _captureGapSumMs;
    private long _captureGapCount;

    /// <summary>Суммарный объём закодированных байт (для битрейта).</summary>
    public long TotalEncodedBytes => Interlocked.Read(ref _totalEncodedBytes);

    /// <summary>Размер последнего закодированного кадра (байт).</summary>
    public long LastFrameBytes => Interlocked.Read(ref _lastFrameBytes);

    /// <summary>Всего закодированных кадров (для частоты кадров продюсера).</summary>
    public long EncodedFrames => Interlocked.Read(ref _encodedFrames);

    /// <summary>Максимальный межкадровой промежуток захвата (ms).</summary>
    public long MaxCaptureGapMs => Interlocked.Read(ref _maxCaptureGapMs);

    /// <summary>Средний межкадровой промежуток захвата (ms).</summary>
    public long AvgCaptureGapMs {
        get {
            long count = Interlocked.Read(ref _captureGapCount);
            return count > 0 ? Interlocked.Read(ref _captureGapSumMs) / count : 0;
        }
    }

    /// <summary>Энкодер, реально выбранный при старте ("none" до StartProcess).</summary>
    public string ActiveEncoder { get; private set; } = "none";

    // Chunk of raw stream (RawVideo mode). Memory ссылается на внутренний
    // переиспользуемый буфер - без копирований и аллокаций на каждый чанк.
    // Подписчик обязан скопировать данные до следующего вызова.
    public event Action<Memory<byte>> OnStreamDataReceived = delegate { };

    /// <summary>
    /// H264-пакет (Annex-B, один access unit) сразу после кодирования.
    /// Аргументы: указатель на данные (валиден только на время вызова),
    /// длина, признак keyframe, Stopwatch-метка захвата исходного кадра.
    /// Вызывается на потоке захвата; подписчик обязан скопировать данные
    /// или положить их в свою очередь и немедленно вернуть управление.
    /// </summary>
    public Action<IntPtr, int, bool, long>? OnH264Packet { get; set; }


    // --------------------------------------------------------------
    // Constructor
    // --------------------------------------------------------------
    public FFMPEGProcessService(in FFmpegMode mode = FFmpegMode.RawVideo, in int outputWidth = 1360, in int outputHeight = 768) {

        ffmpegMode = mode;
        this.outputWidth = outputWidth;
        this.outputHeight = outputHeight;

        frameSize = outputWidth * outputHeight * 3;

        // Native-библиотеки FFmpeg 4.4 лежат в корень приложения.
        ffmpeg.RootPath = AppContext.BaseDirectory;

        AppDomain.CurrentDomain.ProcessExit += (obj, args) => { cts?.Cancel(); };
    }


    // --------------------------------------------------------------
    // Methods
    // --------------------------------------------------------------
    [SkipLocalsInit]
    public void StartProcess() {
        unchecked {
            EnsureDevices();

            cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _encodedFrames, 0);
            Interlocked.Exchange(ref _maxCaptureGapMs, 0);
            Interlocked.Exchange(ref _captureGapSumMs, 0);
            Interlocked.Exchange(ref _captureGapCount, 0);
            _dumpCount = 0;

            captureThread = new Thread(() => CaptureLoop(cts.Token)) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            captureThread.Start();
        }
    }

    /// <summary>Останавливает захват (используется при рестарте качества).</summary>
    public void StopProcess() {
        cts?.Cancel();
        try {
            captureThread?.Join(2000);
        }
        catch { }
    }

    public void SelectQuality(in int quality) {
        frameQuality = quality;
    }

    /// <summary>
    /// Задаёт целевое разрешение видеовывода и CRF (кнопки «Качество» в
    /// Video Screen: 1080p ... 144p). Применяется при следующем StartProcess.
    /// </summary>
    public void SelectResolution(int width, int height, int crf) {
        outputWidth = width;
        outputHeight = height;
        frameSize = width * height * 3;
        this.crf = crf;
    }

    public WriteableBitmap MakeWriteableMipMap() => new WriteableBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Bgr24, BitmapPalettes.WebPalette);

    private static void EnsureDevices() {
        if (!devicesRegistered) {
            // gdigrab (захват экрана) живёт в avdevice - регистрируем устройства.
            ffmpeg.avdevice_register_all();
            devicesRegistered = true;
        }
    }




    // --------------------------------------------------------------
    // Capture loop (runs on background thread)
    // --------------------------------------------------------------
    private unsafe void CaptureLoop(CancellationToken ct) {

        AVFormatContext* ctx = null;
        AVCodecContext* decCtx = null;
        AVCodecContext* encCtx = null;
        SwsContext* sws = null;
        AVFrame* decFrame = null;
        AVFrame* encFrame = null;
        AVPacket* pkt = null;
        AVPacket* encPkt = null;
        GCHandle rgbHandle = default;
        byte[] rgbBuffer = Array.Empty<byte>();

        try {
            bool isH264 = ffmpegMode == FFmpegMode.H264;
            int captureFps = isH264 ? H264CaptureFps : RawCaptureFps;

            // ---- capture: gdigrab ----
            AVInputFormat* gdigrab = ffmpeg.av_find_input_format("gdigrab");
            if (gdigrab == null) {
                return;
            }

            AVDictionary* opts = null;
            ffmpeg.av_dict_set(&opts, "framerate", captureFps.ToString(), 0);
            ffmpeg.av_dict_set(&opts, "draw_mouse", "1", 0);

            int ret = ffmpeg.avformat_open_input(&ctx, "desktop", gdigrab, &opts);
            ffmpeg.av_dict_free(&opts);
            if (ret < 0) {
                return;
            }
            ffmpeg.avformat_find_stream_info(ctx, null);

            AVCodecParameters* par = ctx->streams[0]->codecpar;
            int srcWidth = par->width;
            int srcHeight = par->height;
            AVPixelFormat srcFormat = (AVPixelFormat)par->format;

            // ---- decode: BMP ----
            AVCodec* bmpDec = ffmpeg.avcodec_find_decoder(par->codec_id);
            if (bmpDec == null) {
                return;
            }
            decCtx = ffmpeg.avcodec_alloc_context3(bmpDec);
            ffmpeg.avcodec_parameters_to_context(decCtx, par);
            decCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            if (ffmpeg.avcodec_open2(decCtx, bmpDec, null) < 0) {
                return;
            }

            decFrame = ffmpeg.av_frame_alloc();
            pkt = ffmpeg.av_packet_alloc();

            int dstWidth = 0;
            int dstHeight = 0;

            if (isH264) {
                // Целевое разрешение из кнопок «Качество». Не апскелим выше
                // источника; размеры чётные (требование YUV420P).
                dstWidth = Math.Min(outputWidth, srcWidth) & ~1;
                dstHeight = Math.Min(outputHeight, srcHeight) & ~1;

                // ---- encode: H.264 ----
                // Никакого муксера: пакеты энкодера (Annex-B, один access unit)
                // сразу отдаются подписчику OnH264Packet.
                encCtx = OpenEncoder(crf, dstWidth, dstHeight, captureFps);
                if (encCtx == null) {
                    return;
                }
                encFrame = ffmpeg.av_frame_alloc();
                encFrame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
                encFrame->width = dstWidth;
                encFrame->height = dstHeight;
                ffmpeg.av_frame_get_buffer(encFrame, 32);
                encPkt = ffmpeg.av_packet_alloc();

                sws = ffmpeg.sws_getContext(srcWidth, srcHeight, srcFormat,
                    dstWidth, dstHeight, AVPixelFormat.AV_PIX_FMT_NV12,
                    ffmpeg.SWS_FAST_BILINEAR, null, null, null);
            }
            else {
                // ---- raw: RGB24 в переиспользуемый буфер ----
                rgbBuffer = new byte[frameSize];
                rgbHandle = GCHandle.Alloc(rgbBuffer, GCHandleType.Pinned);

                ffmpeg.av_image_fill_arrays(ref _dstRgb, ref _dstRgbLs,
                    (byte*)rgbHandle.AddrOfPinnedObject(), AVPixelFormat.AV_PIX_FMT_RGB24,
                    outputWidth, outputHeight, 1);

                sws = ffmpeg.sws_getContext(srcWidth, srcHeight, srcFormat,
                    outputWidth, outputHeight, AVPixelFormat.AV_PIX_FMT_RGB24,
                    ffmpeg.SWS_FAST_BILINEAR, null, null, null);
            }

            if (sws == null) {
                return;
            }

            // ---- main loop ----
            // Часы реального времени: pts кадров выставляются по прошедшему
            // времени, чтобы поток оставался синхронизирован с реальным временем.
            Stopwatch wallClock = Stopwatch.StartNew();
            long lastPts = -1;
            long lastFrameMs = -1;
            long lastCaptureTicks = Stopwatch.GetTimestamp();
            CrashLog.Write("capture: entering main loop srcW=" + srcWidth + " srcH=" + srcHeight +
                " dstW=" + (isH264 ? dstWidth : outputWidth) + " dstH=" + (isH264 ? dstHeight : outputHeight) +
                " fps=" + captureFps);

            while (!ct.IsCancellationRequested) {
                ret = ffmpeg.av_read_frame(ctx, pkt);
                if (ret < 0) {
                    break;
                }
                if (pkt->stream_index != 0) {
                    ffmpeg.av_packet_unref(pkt);
                    continue;
                }

                ffmpeg.avcodec_send_packet(decCtx, pkt);
                ffmpeg.av_packet_unref(pkt);
                if (ffmpeg.avcodec_receive_frame(decCtx, decFrame) < 0) {
                    continue;
                }

                // Метка захвата исходного кадра: от неё до копии в GUI
                // считается сквозная задержка пайплайна.
                lastCaptureTicks = Stopwatch.GetTimestamp();

                // Тайминги прихода кадров захвата: межкадровые промежутки -
                // диагностика нерегулярности gdigrab (нестабильный fps).
                long nowMs = wallClock.ElapsedMilliseconds;
                if (lastFrameMs >= 0) {
                    long gap = nowMs - lastFrameMs;
                    if (gap > Interlocked.Read(ref _maxCaptureGapMs)) {
                        Interlocked.Exchange(ref _maxCaptureGapMs, gap);
                    }
                    Interlocked.Add(ref _captureGapSumMs, gap);
                    Interlocked.Increment(ref _captureGapCount);
                }
                lastFrameMs = nowMs;

                if (isH264) {
                    ffmpeg.sws_scale(sws, decFrame->data, decFrame->linesize, 0, decFrame->height,
                        encFrame->data, encFrame->linesize);

                    // DIAG: dump first frames (YUV enc + source dec) for pixel inspection
                    // (включается FFMPEG_DUMP_FRAMES=1; по умолчанию выключен).
                    if (_dumpCount == 0 && Environment.GetEnvironmentVariable("FFMPEG_DUMP_FRAMES") == "1") {
                        _dumpCount++;
                        DumpFrame(decFrame, decFrame->width, decFrame->height, "decframe");
                        DumpFrame(encFrame, encFrame->width, encFrame->height, "encframe");
                    }

                    // pts из реального времени (time_base 1/captureFps): поток
                    // не «разъезжается» относительно часов реального времени.
                    long pts = wallClock.ElapsedMilliseconds * captureFps / 1000;
                    if (pts <= lastPts) {
                        pts = lastPts + 1;
                    }
                    lastPts = pts;
                    encFrame->pts = pts;

                    ffmpeg.avcodec_send_frame(encCtx, encFrame);
                    while (ffmpeg.avcodec_receive_packet(encCtx, encPkt) == 0) {
                        Interlocked.Add(ref _totalEncodedBytes, encPkt->size);
                        Interlocked.Exchange(ref _lastFrameBytes, encPkt->size);
                        Interlocked.Increment(ref _encodedFrames);

                        // Сразу в GUI-пайплайн: копию делает подписчик, здесь
                        // только передаём указатель на данные пакета.
                        Action<IntPtr, int, bool, long>? sink = OnH264Packet;
                        if (sink != null) {
                            bool keyframe = (encPkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                            sink((IntPtr)encPkt->data, encPkt->size, keyframe, lastCaptureTicks);
                        }
                        ffmpeg.av_packet_unref(encPkt);
                    }
                }
                else {
                    ffmpeg.sws_scale(sws, decFrame->data, decFrame->linesize, 0, decFrame->height,
                        _dstRgb, _dstRgbLs);
                    OnStreamDataReceived(new Memory<byte>(rgbBuffer, 0, frameSize));
                }
            }

            // flush encoder: с zerolatency очередь энкодера пуста, но дренируем
            // остаток, чтобы не терять последние пакеты.
            if (isH264 && encCtx != null && encPkt != null) {
                ffmpeg.avcodec_send_frame(encCtx, null);
                while (ffmpeg.avcodec_receive_packet(encCtx, encPkt) == 0) {
                    Action<IntPtr, int, bool, long>? sink = OnH264Packet;
                    if (sink != null) {
                        bool keyframe = (encPkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                        sink((IntPtr)encPkt->data, encPkt->size, keyframe, lastCaptureTicks);
                    }
                    ffmpeg.av_packet_unref(encPkt);
                }
            }
        }
        catch (Exception ex) {
            CrashLog.Write("capture loop: " + ex);
        }
        finally {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (encPkt != null) ffmpeg.av_packet_free(&encPkt);
            if (decFrame != null) ffmpeg.av_frame_free(&decFrame);
            if (encFrame != null) ffmpeg.av_frame_free(&encFrame);
            if (sws != null) ffmpeg.sws_freeContext(sws);
            if (decCtx != null) ffmpeg.avcodec_free_context(&decCtx);
            if (encCtx != null) ffmpeg.avcodec_free_context(&encCtx);
            if (ctx != null) ffmpeg.avformat_close_input(&ctx);
            if (rgbHandle.IsAllocated) rgbHandle.Free();
        }
    }

    // dst-массивы RGB для RawVideo (заполняются в CaptureLoop через av_image_fill_arrays).
    private byte_ptrArray4 _dstRgb;
    private int_array4 _dstRgbLs;


    // --------------------------------------------------------------
    // Encoder selection with fallback
    // --------------------------------------------------------------
    private unsafe AVCodecContext* OpenEncoder(int crf, int width, int height, int fps) {
        // Сначала аппаратные low-latency энкодеры (быстрее и не грузят CPU,
        // который нужен захвату/декоду/GUI), затем программный x264.
        string[] candidates = { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264" };

        // Диагностика: FFMPEG_FORCED_ENCODER ограничивает список одним энкодером.
        string? forced = Environment.GetEnvironmentVariable("FFMPEG_FORCED_ENCODER");
        if (!string.IsNullOrEmpty(forced)) {
            candidates = new[] { forced };
        }

        foreach (string name in candidates) {
            AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name(name);
            if (codec == null) {
                continue;
            }

            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            ConfigureEncoderContext(ctx, name, crf, width, height, fps);

            if (ffmpeg.avcodec_open2(ctx, codec, null) >= 0) {
                ActiveEncoder = name;
                return ctx;
            }
            ffmpeg.avcodec_free_context(&ctx);
        }

        // fallback: первый найденный H264-энкодер
        AVCodec* fallback = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
        if (fallback == null) {
            return null;
        }
        AVCodecContext* fctx = ffmpeg.avcodec_alloc_context3(fallback);
        ConfigureEncoderContext(fctx, "auto", crf, width, height, fps);
        if (ffmpeg.avcodec_open2(fctx, fallback, null) < 0) {
            ffmpeg.avcodec_free_context(&fctx);
            return null;
        }
        ActiveEncoder = "auto";
        return fctx;
    }

    private unsafe void ConfigureEncoderContext(AVCodecContext* ctx, string encoderName, int crf, int width, int height, int fps) {
        ctx->width = width;
        ctx->height = height;
        ctx->time_base = new AVRational { num = 1, den = fps };
        ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
        ctx->gop_size = fps;       // keyframe каждую секунду - быстрая ресинхронизация
        ctx->max_b_frames = 0;     // без B-кадров - нет задержки перестановки
        ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;

        string crfStr = crf.ToString();
        ffmpeg.av_opt_set(ctx->priv_data, "crf", crfStr, 0);
        ffmpeg.av_opt_set(ctx->priv_data, "cq", crfStr, 0);

        // Zero-latency настройки под конкретный энкодер. Если опции нет
        // в этой сборке FFmpeg - av_opt_set вернёт ошибку (игнорируем).
        switch (encoderName) {
            case "libx264":
                ffmpeg.av_opt_set(ctx->priv_data, "preset", "veryfast", 0);
                ffmpeg.av_opt_set(ctx->priv_data, "tune", "zerolatency", 0);
                break;
            case "h264_nvenc":
                // p1 - самый быстрый пресет (минимальная задержка); "ll" - старый алиас.
                if (!TryOpt(ctx, "preset", "p1")) {
                    TryOpt(ctx, "preset", "ll");
                }
                TryOpt(ctx, "tune", "ull");        // ultra-low-latency, если поддержан
                TryOpt(ctx, "zerolatency", "1");
                TryOpt(ctx, "rc-lookahead", "0");
                TryOpt(ctx, "delay", "0");         // без очереди кадров на выходе
                TryOpt(ctx, "bf", "0");
                break;
            case "h264_qsv":
                TryOpt(ctx, "LowDelayKeyPicture", "1");
                TryOpt(ctx, "async_depth", "1");
                TryOpt(ctx, "look_ahead", "0");
                break;
            case "h264_amf":
            case "h264_mf":
                TryOpt(ctx, "quality", "speed");
                break;
        }
    }

    /// <summary>Ставит опцию энкодера; false = опции нет в этой сборке.</summary>
    private unsafe bool TryOpt(AVCodecContext* ctx, string name, string value) {
        // Отрицательный код = опция отсутствует - не критично.
        return ffmpeg.av_opt_set(ctx->priv_data, name, value, 0) >= 0;
    }

    /// <summary>DIAG: дамп плоскостей кадра в raw + sidecar (format/width/height/linesize).</summary>
    private unsafe void DumpFrame(AVFrame* f, int w, int h, string name) {
        try {
            int p0 = f->linesize[0] * f->height;
            int p1 = f->linesize[1] * ((f->height + 1) / 2);
            int p2 = f->linesize[2] * ((f->height + 1) / 2);
            byte[] buf = new byte[p0 + p1 + p2];
            int off = 0;
            Marshal.Copy((IntPtr)f->data[0], buf, off, p0); off += p0;
            if (p1 > 0) { Marshal.Copy((IntPtr)f->data[1], buf, off, p1); off += p1; }
            if (p2 > 0) { Marshal.Copy((IntPtr)f->data[2], buf, off, p2); }
            File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".raw"), buf);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, name + ".txt"),
                $"format={f->format} width={w} height={h} ls0={f->linesize[0]} ls1={f->linesize[1]} ls2={f->linesize[2]}");
        } catch { }
    }

    ~FFMPEGProcessService() {
        cts?.Cancel();
        try {
            captureThread?.Join(500);
        }
        catch { }
    }
}
