using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;

namespace ComChat.Services;

/// <summary>
/// Zero-latency H.264 декодер для Video Screen.
/// Без демуксера, без playback-clock, без буфера воспроизведения:
/// каждый Annex-B пакет от энкодера декодируется сразу (AV_CODEC_FLAG_LOW_DELAY,
/// один поток - без frame-threading задержки), готовый кадр конвертируется в
/// BGR24 в double-buffer, побеждает всегда самый свежий кадр. GUI по событию
/// рендера забирает новейший кадр в WriteableBitmap.
/// Если декодер не успевает, очередь ограничена: старые пакеты дропаются до
/// ближайшего keyframe, декодер сбрасывается и продолжает с него - задержка
/// не накапливается.
/// </summary>
internal sealed unsafe class LowLatencyH264Decoder : IDisposable {

    // Максимум пакетов в очереди декодера (≈ MaxQueuedPackets кадров).
    // При переполнении старые пакеты дропаются до следующего keyframe.
    private const int MaxQueuedPackets = 8;

    private readonly struct PacketDesc {
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly bool Keyframe;
        public readonly long CaptureTicks;

        public PacketDesc(byte[] buffer, int length, bool keyframe, long captureTicks) {
            Buffer = buffer;
            Length = length;
            Keyframe = keyframe;
            CaptureTicks = captureTicks;
        }
    }

    // ---- входящая очередь (producer: поток захвата, consumer: поток декода) ----
    private readonly object queueLock = new();
    private readonly Queue<PacketDesc> queue = new();
    private bool waitForKeyframe = true;
    private bool flushNeeded;
    private bool stopping;
    private Thread? thread;

    // ---- общий буфер последнего кадра ----
    // Два буфера: декодер пишет в writeSlot (не совпадает с frontSlot),
    // затем под frameLock делает его frontSlot. GUI копирует frontSlot
    // под тем же frameLock. Гонок нет и лишних копий тоже.
    private readonly object frameLock = new();
    private readonly IntPtr[] buffers = new IntPtr[2];
    private int bufferWidth;
    private int bufferHeight;
    private int frontSlot = -1;
    private int writeSlot;
    private long frameVersion;
    private long copiedVersion = -1;
    private int frameWidth;
    private int frameHeight;
    private long frontCaptureTicks;

    // ---- статистика ----
    private long _decodedFrames;
    private long _droppedPackets;
    private long _lastDecodeTicks;
    private long _lastLatencyTicks;

    public long DecodedFrames => Interlocked.Read(ref _decodedFrames);
    public long DroppedPackets => Interlocked.Read(ref _droppedPackets);

    /// <summary>Новейший кадр опубликован (вызывается на потоке декодера).</summary>
    public Action? FrameReady;

    public int QueuedPackets {
        get {
            lock (queueLock) {
                return queue.Count;
            }
        }
    }

    /// <summary>Время декода последнего пакета + конвертации кадра, мс.</summary>
    public double LastDecodeMs => Interlocked.Read(ref _lastDecodeTicks) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Сквозная задержка: от получения кадра захвата до копии в GUI, мс.</summary>
    public double LastLatencyMs => Interlocked.Read(ref _lastLatencyTicks) * 1000.0 / Stopwatch.Frequency;

    public void Start() {
        thread = new Thread(DecodeLoop) {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "H264LowLatencyDecoder"
        };
        thread.Start();
    }

    /// <summary>
    /// Producer (поток захвата): один закодированный Annex-B пакет.
    /// Копирует данные в пул-буфер и сразу возвращает управление, никогда не блокируется.
    /// </summary>
    public void Enqueue(IntPtr data, int length, bool keyframe, long captureTicks) {
        if (length <= 0) {
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        Marshal.Copy(data, buffer, 0, length);
        EnqueueOwned(buffer, length, keyframe, captureTicks);
    }

    /// <summary>
    /// Producer (сетевой приёмник): один закодированный Annex-B пакет из
    /// массива. Копирует данные в пул-буфер и сразу возвращает управление.
    /// </summary>
    public void Enqueue(byte[] data, int length, bool keyframe, long captureTicks) {
        if (data == null || length <= 0 || length > data.Length) {
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        Buffer.BlockCopy(data, 0, buffer, 0, length);
        EnqueueOwned(buffer, length, keyframe, captureTicks);
    }

    /// <summary>
    /// Потеря пакета в потоке (UDP): дальнейшие P-пакеты ссылаются на
    /// пропущенные кадры. Сбрасываем очередь и ждём следующий keyframe,
    /// с него декодер продолжает с чистого состояния.
    /// </summary>
    public void NotifyLoss() {
        lock (queueLock) {
            if (stopping) {
                return;
            }
            waitForKeyframe = true;
            flushNeeded = true;
            while (queue.Count > 0) {
                PacketDesc old = queue.Dequeue();
                ArrayPool<byte>.Shared.Return(old.Buffer);
                Interlocked.Increment(ref _droppedPackets);
            }
        }
    }

    private void EnqueueOwned(byte[] buffer, int length, bool keyframe, long captureTicks) {
        lock (queueLock) {
            if (stopping) {
                ArrayPool<byte>.Shared.Return(buffer);
                return;
            }

            if (waitForKeyframe) {
                if (!keyframe) {
                    ArrayPool<byte>.Shared.Return(buffer);
                    Interlocked.Increment(ref _droppedPackets);
                    return;
                }
                waitForKeyframe = false;
                flushNeeded = true;
            }

            if (queue.Count >= MaxQueuedPackets) {
                // Декодер отстал: выкидываем всю очередь и перезапускаемся
                // с ближайшего keyframe, чтобы не копить задержку.
                while (queue.Count > 0) {
                    PacketDesc old = queue.Dequeue();
                    ArrayPool<byte>.Shared.Return(old.Buffer);
                    Interlocked.Increment(ref _droppedPackets);
                }
                flushNeeded = true;
                if (!keyframe) {
                    waitForKeyframe = true;
                    ArrayPool<byte>.Shared.Return(buffer);
                    Interlocked.Increment(ref _droppedPackets);
                    return;
                }
            }

            queue.Enqueue(new PacketDesc(buffer, length, keyframe, captureTicks));
            Monitor.Pulse(queueLock);
        }
    }

    private void DecodeLoop() {
        AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        AVCodecContext* decCtx = null;
        AVFrame* frame = null;
        AVPacket* pkt = null;
        SwsContext* sws = null;

        try {
            if (codec == null) {
                CrashLog.Write("decoder: h264 decoder not found");
                return;
            }

            decCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (decCtx == null) {
                return;
            }
            // Низкая задержка: никакого frame-threading и переупорядочивания.
            decCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            decCtx->thread_count = 1;
            if (ffmpeg.avcodec_open2(decCtx, codec, null) < 0) {
                CrashLog.Write("decoder: avcodec_open2 failed");
                return;
            }

            frame = ffmpeg.av_frame_alloc();
            pkt = ffmpeg.av_packet_alloc();
            if (frame == null || pkt == null) {
                return;
            }

            while (true) {
                PacketDesc item;
                bool doFlush;
                lock (queueLock) {
                    while (queue.Count == 0 && !stopping) {
                        Monitor.Wait(queueLock);
                    }
                    if (queue.Count == 0) {
                        break; // stopping
                    }
                    item = queue.Dequeue();
                    doFlush = flushNeeded;
                    flushNeeded = false;
                }

                long startTicks = Stopwatch.GetTimestamp();
                try {
                    if (doFlush) {
                        ffmpeg.avcodec_flush_buffers(decCtx);
                    }

                    if (ffmpeg.av_new_packet(pkt, item.Length) < 0) {
                        continue;
                    }
                    Marshal.Copy(item.Buffer, 0, (IntPtr)pkt->data, item.Length);
                    int sendRet = ffmpeg.avcodec_send_packet(decCtx, pkt);
                    ffmpeg.av_packet_unref(pkt);

                    if (sendRet >= 0) {
                        // Забираем все готовые кадры; в общий буфер попадает
                        // последний (самый свежий), предыдущие перезаписываются.
                        while (true) {
                            int recRet = ffmpeg.avcodec_receive_frame(decCtx, frame);
                            if (recRet < 0) {
                                break;
                            }
                            PublishDecodedFrame(frame, ref sws, item.CaptureTicks);
                            ffmpeg.av_frame_unref(frame);
                        }
                    }
                }
                finally {
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                    Interlocked.Exchange(ref _lastDecodeTicks, Stopwatch.GetTimestamp() - startTicks);
                }
            }
        }
        catch (Exception ex) {
            CrashLog.Write("decoder loop: " + ex);
        }
        finally {
            if (sws != null) {
                ffmpeg.sws_freeContext(sws);
            }
            if (pkt != null) {
                ffmpeg.av_packet_free(&pkt);
            }
            if (frame != null) {
                ffmpeg.av_frame_free(&frame);
            }
            if (decCtx != null) {
                ffmpeg.avcodec_free_context(&decCtx);
            }
        }
    }

    private void PublishDecodedFrame(AVFrame* frame, ref SwsContext* sws, long captureTicks) {
        int w = frame->width;
        int h = frame->height;
        if (w <= 0 || h <= 0) {
            return;
        }

        AVPixelFormat format = (AVPixelFormat)frame->format;
        if (sws == null) {
            sws = ffmpeg.sws_getContext(w, h, format, w, h, AVPixelFormat.AV_PIX_FMT_BGR24,
                ffmpeg.SWS_FAST_BILINEAR, null, null, null);
            if (sws == null) {
                return;
            }
        }

        EnsureBuffers(w, h);

        int slot = writeSlot;
        int stride = w * 3;
        byte_ptrArray4 dstData = default;
        int_array4 dstLines = default;
        ffmpeg.av_image_fill_arrays(ref dstData, ref dstLines, (byte*)buffers[slot],
            AVPixelFormat.AV_PIX_FMT_BGR24, w, h, 1);
        ffmpeg.sws_scale(sws, frame->data, frame->linesize, 0, h, dstData, dstLines);

        lock (frameLock) {
            frontSlot = slot;
            writeSlot = slot ^ 1;
            frameWidth = w;
            frameHeight = h;
            frontCaptureTicks = captureTicks;
            frameVersion++;
        }
        Interlocked.Increment(ref _decodedFrames);

        try {
            FrameReady?.Invoke();
        }
        catch (Exception ex) {
            CrashLog.Write("decoder frame-ready: " + ex);
        }
    }

    private void EnsureBuffers(int width, int height) {
        if (bufferWidth == width && bufferHeight == height && buffers[0] != IntPtr.Zero && buffers[1] != IntPtr.Zero) {
            return;
        }

        int size = width * height * 3;
        IntPtr b0 = Marshal.AllocHGlobal(size);
        IntPtr b1 = Marshal.AllocHGlobal(size);
        lock (frameLock) {
            FreeBuffers();
            buffers[0] = b0;
            buffers[1] = b1;
            bufferWidth = width;
            bufferHeight = height;
            frontSlot = -1;
            writeSlot = 0;
            frameVersion++;
        }
    }

    private void FreeBuffers() {
        for (int i = 0; i < buffers.Length; i++) {
            if (buffers[i] != IntPtr.Zero) {
                Marshal.FreeHGlobal(buffers[i]);
                buffers[i] = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// Размер последнего опубликованного кадра (для создания WriteableBitmap).
    /// </summary>
    public bool TryGetFrameSize(out int width, out int height) {
        lock (frameLock) {
            width = frameWidth;
            height = frameHeight;
            return frontSlot >= 0 && width > 0 && height > 0;
        }
    }

    /// <summary>
    /// Копирует новейший кадр (если он ещё не был скопирован) в BGR24-буфер
    /// назначения с заданным шагом строки. Вызывается из GUI-потока.
    /// Возвращает true, если кадр скопирован.
    /// </summary>
    public bool CopyLatestFrame(IntPtr destination, int destinationStride) {
        lock (frameLock) {
            if (frontSlot < 0 || frameVersion == copiedVersion) {
                return false;
            }
            copiedVersion = frameVersion;

            int w = frameWidth;
            int h = frameHeight;
            int rowBytes = w * 3;
            IntPtr source = buffers[frontSlot];
            if (destinationStride == rowBytes) {
                Buffer.MemoryCopy((void*)source, (void*)destination, (long)rowBytes * h, (long)rowBytes * h);
            }
            else {
                for (int y = 0; y < h; y++) {
                    Buffer.MemoryCopy(
                        (byte*)source + (long)y * rowBytes,
                        (byte*)destination + (long)y * destinationStride,
                        rowBytes, rowBytes);
                }
            }

            Volatile.Write(ref _lastLatencyTicks, Stopwatch.GetTimestamp() - frontCaptureTicks);
            return true;
        }
    }

    /// <summary>Останавливает поток декодера и возвращает все буферы в пул.</summary>
    public void Stop() {
        lock (queueLock) {
            if (stopping) {
                return;
            }
            stopping = true;
            while (queue.Count > 0) {
                PacketDesc old = queue.Dequeue();
                ArrayPool<byte>.Shared.Return(old.Buffer);
            }
            Monitor.PulseAll(queueLock);
        }

        Thread? t = thread;
        thread = null;
        if (t != null && t != Thread.CurrentThread) {
            if (!t.Join(2000)) {
                CrashLog.Write("decoder: thread join timeout");
            }
        }
    }

    public void Dispose() {
        Stop();
        lock (frameLock) {
            FreeBuffers();
            frontSlot = -1;
            int w = frameWidth, h = frameHeight;
            frameWidth = 0;
            frameHeight = 0;
            _ = w;
            _ = h;
        }
    }
}
