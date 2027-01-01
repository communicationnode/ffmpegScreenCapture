using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;

namespace ComChat.Services;

/// <summary>
/// Дополнительная LAN-трансляция для совместимых плееров (VLC и др.):
/// закодированные H.264 access units (Annex-B) упаковываются в MPEG-TS
/// муксером FFmpeg (avformat, формат "mpegts") и отправляются UDP-дейтаграммами
/// (broadcast) на порт MpegTsPort. VLC открывает udp://@:42000.
/// Вывод муксера идёт через кастомный AVIO write-callback прямо в UDP-сокет:
/// буфер AVIO = 7 TS-пакетов (1316 байт) = одна дейтаграмма; avio_flush после
/// каждого кадра держит минимальную задержку.
/// Пакеты подаются с потока захвата/энкодирования, вызовы сериализованы
/// внутренним lock (Publish/Stop можно звать из разных потоков).
/// </summary>
internal sealed unsafe class LanMpegTsPublisher : IDisposable {

    private const int TsPacketSize = 188;
    private const int TsPacketsPerDatagram = 7;
    private const int AvioBufferSize = TsPacketSize * TsPacketsPerDatagram;

    private readonly object sync = new();

    private Socket? socket;
    private IPEndPoint[] endpoints = Array.Empty<IPEndPoint>();

    private AVFormatContext* fmtCtx;
    private AVIOContext* avioCtx;
    private AVPacket* pkt;
    private avio_alloc_context_write_packet? writeCallback;
    private GCHandle selfHandle;
    private bool headerWritten;
    private bool disposed;
    private bool initFailed;

    private int width;
    private int height;
    private int fps = 60;

    private long firstTicks;
    private long lastPts = -1;

    private long packetsCounter;
    private long datagramsCounter;
    private long bytesCounter;
    private long errorsCounter;

    public long Packets => Interlocked.Read(ref packetsCounter);
    public long Datagrams => Interlocked.Read(ref datagramsCounter);
    public long Bytes => Interlocked.Read(ref bytesCounter);
    public long Errors => Interlocked.Read(ref errorsCounter);

    /// <summary>
    /// Запуск рассылки MPEG-TS. host - адрес назначения (broadcast или unicast),
    /// port - UDP-порт, width/height/fps - параметры видеопотока для муксера.
    /// </summary>
    public void Start(string host, int port, int width, int height, int fps) {
        IPAddress address = IPAddress.Broadcast;
        if (IPAddress.TryParse(host, out IPAddress? parsed) && parsed != null) {
            address = parsed;
        }
        Start(new[] { new IPEndPoint(address, port) }, width, height, fps);
    }

    /// <summary>
    /// Запуск рассылки MPEG-TS на одну или несколько целей (broadcast/unicast).
    /// Каждая дейтаграмма уходит на все адреса списка.
    /// </summary>
    public void Start(IReadOnlyList<IPEndPoint> targets, int width, int height, int fps) {
        lock (sync) {
            if (disposed) {
                throw new ObjectDisposedException(nameof(LanMpegTsPublisher));
            }
            if (socket != null) {
                return;
            }
            if (targets == null || targets.Count == 0) {
                throw new ArgumentException("no targets", nameof(targets));
            }

            IPEndPoint[] list = new IPEndPoint[targets.Count];
            for (int i = 0; i < targets.Count; i++) {
                list[i] = targets[i];
            }
            endpoints = list;

            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.EnableBroadcast = true;
            s.SendBufferSize = 4 * 1024 * 1024;
            socket = s;

            this.width = width;
            this.height = height;
            this.fps = fps > 0 ? fps : 60;
            firstTicks = 0;
            lastPts = -1;
            headerWritten = false;
            initFailed = false;
            fmtCtx = null;
            avioCtx = null;
            pkt = null;
        }
    }

    /// <summary>
    /// Один закодированный H.264 access unit (Annex-B) от энкодера.
    /// Муксер лениво инициализируется по первому пакету (из него извлекаются
    /// SPS/PPS для extradata). Потокобезопасно (lock).
    /// </summary>
    public void Publish(IntPtr data, int length, bool keyframe, long captureTicks) {
        if (data == IntPtr.Zero || length <= 0) {
            return;
        }

        lock (sync) {
            if (socket == null || disposed || initFailed) {
                return;
            }
            if (!headerWritten) {
                if (!OpenMuxerLocked(data, length)) {
                    initFailed = true;
                    return;
                }
            }
            if (fmtCtx == null || avioCtx == null || pkt == null) {
                return;
            }

            try {
                if (firstTicks == 0) {
                    firstTicks = captureTicks;
                }
                long pts = (long)((double)(captureTicks - firstTicks) * 90000.0 / Stopwatch.Frequency);
                if (pts <= lastPts) {
                    pts = lastPts + 1;
                }
                lastPts = pts;

                // AVPacket ссылается на буфер энкодера без копирования;
                // av_write_frame (не interleaved) его не забирает и не освобождает.
                pkt->data = (byte*)data;
                pkt->size = length;
                pkt->stream_index = 0;
                pkt->pts = pts;
                pkt->dts = pts;
                pkt->duration = 90000 / fps;
                pkt->flags = keyframe ? ffmpeg.AV_PKT_FLAG_KEY : 0;

                int ret = ffmpeg.av_write_frame(fmtCtx, pkt);

                // Отцепляем чужой буфер до любого av_packet_unref/освобождения.
                pkt->data = null;
                pkt->size = 0;
                pkt->buf = null;
                pkt->side_data = null;
                pkt->side_data_elems = 0;

                if (ret < 0) {
                    Interlocked.Increment(ref errorsCounter);
                    CrashLog.Write("vlc ts: av_write_frame failed ret=" + ret);
                    return;
                }
                ffmpeg.avio_flush(avioCtx);
                Interlocked.Increment(ref packetsCounter);
            }
            catch (Exception ex) {
                Interlocked.Increment(ref errorsCounter);
                CrashLog.Write("vlc ts publish: " + ex);
            }
        }
    }

    private bool OpenMuxerLocked(IntPtr firstFrameData, int firstFrameLength) {
        AVFormatContext* oc = null;
        try {
            int ret = ffmpeg.avformat_alloc_output_context2(&oc, null, "mpegts", null);
            if (ret < 0 || oc == null) {
                CrashLog.Write("vlc ts: alloc_output_context2 failed ret=" + ret);
                return false;
            }

            AVStream* st = ffmpeg.avformat_new_stream(oc, null);
            if (st == null) {
                CrashLog.Write("vlc ts: avformat_new_stream failed");
                ffmpeg.avformat_free_context(oc);
                return false;
            }
            st->id = 0;
            st->time_base = new AVRational { num = 1, den = 90000 };
            st->avg_frame_rate = new AVRational { num = fps, den = 1 };

            AVCodecParameters* par = st->codecpar;
            par->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
            par->codec_id = AVCodecID.AV_CODEC_ID_H264;
            par->width = width;
            par->height = height;
            par->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;

            // SPS/PPS из первого keyframe (Annex-B) -> extradata муксера.
            byte[]? extradata = ExtractSpsPps(firstFrameData, firstFrameLength);
            if (extradata != null && extradata.Length > 0) {
                void* mem = ffmpeg.av_malloc((ulong)extradata.Length);
                if (mem != null) {
                    Marshal.Copy(extradata, 0, (IntPtr)mem, extradata.Length);
                    par->extradata = (byte*)mem;
                    par->extradata_size = extradata.Length;
                }
            }

            byte* avioBuffer = (byte*)ffmpeg.av_malloc(AvioBufferSize);
            if (avioBuffer == null) {
                CrashLog.Write("vlc ts: av_malloc avio buffer failed");
                ffmpeg.avformat_free_context(oc);
                return false;
            }

            selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            avio_alloc_context_write_packet cb = WriteCallback;
            writeCallback = cb;
            AVIOContext* pb = ffmpeg.avio_alloc_context(
                avioBuffer,
                AvioBufferSize,
                1,
                GCHandle.ToIntPtr(selfHandle).ToPointer(),
                null,
                cb,
                null);
            if (pb == null) {
                CrashLog.Write("vlc ts: avio_alloc_context failed");
                selfHandle.Free();
                writeCallback = null;
                ffmpeg.av_free(avioBuffer);
                ffmpeg.avformat_free_context(oc);
                return false;
            }

            oc->pb = pb;
            oc->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            oc->flags |= ffmpeg.AVFMT_FLAG_FLUSH_PACKETS;

            fmtCtx = oc;
            avioCtx = pb;

            AVDictionary* opts = null;
            ret = ffmpeg.avformat_write_header(oc, &opts);
            if (opts != null) {
                ffmpeg.av_dict_free(&opts);
            }
            if (ret < 0) {
                CrashLog.Write("vlc ts: avformat_write_header failed ret=" + ret);
                CloseMuxerLocked();
                return false;
            }

            pkt = ffmpeg.av_packet_alloc();
            if (pkt == null) {
                CrashLog.Write("vlc ts: av_packet_alloc failed");
                CloseMuxerLocked();
                return false;
            }

            headerWritten = true;
            return true;
        }
        catch (Exception ex) {
            CrashLog.Write("vlc ts open: " + ex);
            CloseMuxerLocked();
            return false;
        }
    }

    /// <summary>AVIO write-callback: каждая порция TS-пакетов уходит одной UDP-дейтаграммой.</summary>
    private int WriteCallback(void* opaque, byte* buf, int bufSize) {
        try {
            if (opaque == null || bufSize <= 0) {
                return bufSize;
            }
            GCHandle handle = GCHandle.FromIntPtr((IntPtr)opaque);
            if (handle.Target is LanMpegTsPublisher self) {
                return self.SendDatagram(buf, bufSize);
            }
        }
        catch {
            // Ошибки отправки не должны ломать муксер.
        }
        return bufSize;
    }

    private int SendDatagram(byte* buf, int size) {
        Socket? s = socket;
        IPEndPoint[] targets = endpoints;
        if (s == null || targets.Length == 0) {
            return size;
        }
        ReadOnlySpan<byte> span = new ReadOnlySpan<byte>(buf, size);
        for (int i = 0; i < targets.Length; i++) {
            try {
                s.SendTo(span, SocketFlags.None, targets[i]);
                Interlocked.Increment(ref datagramsCounter);
                Interlocked.Add(ref bytesCounter, size);
            }
            catch (Exception ex) {
                Interlocked.Increment(ref errorsCounter);
                if ((Interlocked.Read(ref errorsCounter) % 100) == 1) {
                    CrashLog.Write("vlc ts send " + targets[i] + ": " + ex.Message);
                }
            }
        }
        return size;
    }

    /// <summary>Достаёт NAL SPS (7) и PPS (8) из Annex-B пакета в виде Annex-B extradata.</summary>
    private static byte[]? ExtractSpsPps(IntPtr data, int length) {
        if (length <= 0 || length > UdpVideoProtocol.MaxPacketBytes) {
            return null;
        }
        byte[] buf = new byte[length];
        Marshal.Copy(data, buf, 0, length);

        List<int> nalStarts = new List<int>();
        for (int i = 0; i + 3 < length; i++) {
            if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1) {
                nalStarts.Add(i + 3);
                i += 2;
            }
        }
        if (nalStarts.Count == 0) {
            return null;
        }

        using MemoryStream ms = new MemoryStream();
        byte[] startCode = { 0, 0, 0, 1 };
        for (int k = 0; k < nalStarts.Count; k++) {
            int ns = nalStarts[k];
            int ne = k + 1 < nalStarts.Count ? nalStarts[k + 1] - 3 : length;
            while (ne > ns && buf[ne - 1] == 0) {
                ne--;
            }
            if (ns >= ne) {
                continue;
            }
            int type = buf[ns] & 0x1F;
            if (type == 7 || type == 8) {
                ms.Write(startCode, 0, startCode.Length);
                ms.Write(buf, ns, ne - ns);
            }
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private void CloseMuxerLocked() {
        headerWritten = false;

        if (pkt != null) {
            AVPacket* p = pkt;
            pkt = null;
            ffmpeg.av_packet_free(&p);
        }

        AVFormatContext* oc = fmtCtx;
        fmtCtx = null;
        if (oc != null) {
            ffmpeg.avformat_free_context(oc);
        }

        AVIOContext* pb = avioCtx;
        avioCtx = null;
        if (pb != null) {
            ffmpeg.av_free(pb->buffer);
            pb->buffer = null;
            ffmpeg.avio_context_free(&pb);
        }

        if (selfHandle.IsAllocated) {
            selfHandle.Free();
        }
        writeCallback = null;
    }

    public void Stop() {
        lock (sync) {
            if (socket == null && fmtCtx == null && avioCtx == null) {
                return;
            }
            // Финальный flush/трейлер муксера (PAT/PMT) до закрытия сокета.
            if (fmtCtx != null && headerWritten) {
                try {
                    ffmpeg.av_write_trailer(fmtCtx);
                    ffmpeg.avio_flush(avioCtx);
                }
                catch (Exception ex) {
                    CrashLog.Write("vlc ts trailer: " + ex);
                }
                headerWritten = false;
            }
            CloseMuxerLocked();

            Socket? s = socket;
            socket = null;
            endpoints = Array.Empty<IPEndPoint>();
            s?.Dispose();
        }
    }

    public void Dispose() {
        lock (sync) {
            disposed = true;
        }
        Stop();
    }
}
