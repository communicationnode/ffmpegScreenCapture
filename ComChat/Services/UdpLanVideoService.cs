using System;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MemoryPack;

namespace ComChat.Services {

    /// <summary>
    /// Заголовок одного UDP-сегмента видеопотока. Сериализуется MemoryPack
    /// через source-generated сериализатор ([MemoryPackable] + генератор),
    /// поэтому решение AOT-safe: рефлексии нет.
    /// </summary>
    [MemoryPackable]
    public partial class UdpVideoChunkHeader {
        /// <summary>Магия протокола "CHVM" - отсев чужого UDP-трафика.</summary>
        public uint Magic { get; set; }
        public byte Version { get; set; }
        /// <summary>0 = BGR24 (плотный, без выравнивания).</summary>
        public byte Format { get; set; }
        /// <summary>Сквозной номер сегмента (диагностика потерь).</summary>
        public uint Seq { get; set; }
        /// <summary>Идентификатор кадра: все сегменты одного кадра имеют его.</summary>
        public ulong FrameId { get; set; }
        public ushort ChunkIndex { get; set; }
        public ushort ChunkCount { get; set; }
        public ushort Width { get; set; }
        public ushort Height { get; set; }
        /// <summary>Stopwatch-метка захвата исходного кадра (сквозная задержка).</summary>
        public long CaptureTicks { get; set; }
    }

    /// <summary>Собранный кадр, выданный приёмщиком.</summary>
    public sealed class UdpLanVideoFrame {
        public readonly byte[] Bgr;
        public readonly int Width;
        public readonly int Height;
        public readonly ulong FrameId;
        public readonly long CaptureTicks;

        public UdpLanVideoFrame(byte[] bgr, int width, int height, ulong frameId, long captureTicks) {
            Bgr = bgr;
            Width = width;
            Height = height;
            FrameId = frameId;
            CaptureTicks = captureTicks;
        }
    }

    /// <summary>
    /// UDP LAN интерфейс видеопотока - передатчик.
    /// BGR24-кадры режутся на сегменты по PayloadSize байт и рассылаются
    /// одним UDP-сообщением (broadcast или unicast) на LAN-порт.
    /// Кадр копируется в пул-буфер и отдаётся фоновому отправителю:
    /// вызывающий поток (UI) никогда не блокируется. При отставании очереди
    /// старые кадры дропаются - 전송 остаётся "живым", задержка не накапливается.
    /// </summary>
    public sealed class UdpLanVideoPublisher : IDisposable {

        /// <summary>
        /// Размер полезной нагрузки сегмента (в пределах MTU Ethernet).
        /// Настраиваемо для диагностики: большие значения (jumbograms) дробятся
        /// IP-фрагментами и уменьшают число системных вызовов sendto.
        /// </summary>
        public static int PayloadSize = 1400;

        private const uint Magic = 0x4348564d; // "CHVM"
        private const byte Version = 1;
        private const byte FormatBgr24 = 0;
        private const int MaxQueuedFrames = 8;

        private readonly struct Frame {
            public readonly byte[] Bgr;
            public readonly int Width;
            public readonly int Height;
            public readonly long CaptureTicks;

            public Frame(byte[] bgr, int width, int height, long captureTicks) {
                Bgr = bgr;
                Width = width;
                Height = height;
                CaptureTicks = captureTicks;
            }
        }

        private readonly object queueLock = new();
        private readonly System.Collections.Generic.Queue<Frame> queue = new();
        private bool stopping;
        private Thread? thread;
        private UdpClient? udp;
        private IPEndPoint endpoint;

        private ulong nextFrameId;
        private uint seq;

        public long SentFrames => Interlocked.Read(ref SentFramesCounter);
        public long DroppedFrames => Interlocked.Read(ref DroppedFramesCounter);
        public bool IsRunning => thread != null;

        /// <summary>
        /// Запуск отправки. host - адрес назначения или "255.255.255.255"
        /// (broadcast внутри подсети). port - UDP-порт приёмника.
        /// </summary>
        public void Start(string host, int port, string? localBind = null) {
            IPAddress address;
            if (!IPAddress.TryParse(host, out address)) {
                address = IPAddress.Broadcast;
            }
            endpoint = new IPEndPoint(address, port);

            if (localBind != null && IPAddress.TryParse(localBind, out IPAddress local)) {
                // Привязка к локальному LAN-адресу: стабильный маршрут
                // без опроса всех адаптеров на каждый sendto.
                udp = new UdpClient(new IPEndPoint(local, 0));
            }
            else {
                udp = new UdpClient();
            }
            udp.EnableBroadcast = true;

            thread = new Thread(SendLoop) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "UdpLanVideoPublisher"
            };
            thread.Start();
        }

        /// <summary>
        /// Копирует кадр в пул-буфер и ставит в очередь отправки.
        /// Буфер принадлежит отправителю (возвращается в пул после отправки).
        /// Никогда не блокируется.
        /// </summary>
        public void Publish(byte[] bgr, int width, int height, long captureTicks) {
            if (stopping || bgr == null || width <= 0 || height <= 0) {
                return;
            }

            // Копия в пул-буфер: вызывающий массив не принадлежит пулу,
            // отправитель возвращает именно арендованный буфер.
            int total = width * height * 3;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(total);
            Buffer.BlockCopy(bgr, 0, buffer, 0, total);

            lock (queueLock) {
                if (stopping) {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return;
                }
                while (queue.Count >= MaxQueuedFrames) {
                    Frame old = queue.Dequeue();
                    ArrayPool<byte>.Shared.Return(old.Bgr);
                    Interlocked.Increment(ref DroppedFramesCounter);
                }
                queue.Enqueue(new Frame(buffer, width, height, captureTicks));
                Monitor.Pulse(queueLock);
            }
        }

        // отдельное поле из-за Interlocked над struct-полем очереди
        private long DroppedFramesCounter;

        private void SendLoop() {
            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(128);

            try {
                while (true) {
                    Frame item;
                    lock (queueLock) {
                        while (queue.Count == 0 && !stopping) {
                            Monitor.Wait(queueLock);
                        }
                        if (queue.Count == 0) {
                            break; // stopping
                        }
                        item = queue.Dequeue();
                    }

                    try {
                        SendFrame(item, headerBuf);
                    }
                    catch (Exception ex) {
                        CrashLog.Write("udp publisher: " + ex);
                    }
                    finally {
                        ArrayPool<byte>.Shared.Return(item.Bgr);
                    }
                }
            }
            catch (Exception ex) {
                CrashLog.Write("udp publisher loop: " + ex);
            }
            finally {
                ArrayPool<byte>.Shared.Return(headerBuf);
            }
        }

        private void SendFrame(Frame item, byte[] headerBuf) {
            UdpClient client = udp;
            IPEndPoint ep = endpoint;
            if (client == null) {
                return;
            }

            int payloadSize = PayloadSize;
            int total = item.Width * item.Height * 3;
            byte[] datagram = ArrayPool<byte>.Shared.Rent(payloadSize + 128);
            try {
                int chunkCount = (total + payloadSize - 1) / payloadSize;
                if (chunkCount == 0) {
                    return;
                }

                ulong frameId = nextFrameId++;

                for (int c = 0; c < chunkCount; c++) {
                    UdpVideoChunkHeader header = new UdpVideoChunkHeader {
                        Magic = Magic,
                        Version = Version,
                        Format = FormatBgr24,
                        Seq = ++seq,
                        FrameId = frameId,
                        ChunkIndex = (ushort)c,
                        ChunkCount = (ushort)chunkCount,
                        Width = (ushort)item.Width,
                        Height = (ushort)item.Height,
                        CaptureTicks = item.CaptureTicks
                    };

                    byte[] headerBytes = MemoryPackSerializer.Serialize(header);
                    int headerLen = headerBytes.Length;
                    int payloadLen = Math.Min(payloadSize, total - c * payloadSize);

                    // Разметка: [2 байта длины заголовка][MemoryPack-заголовок][payload]
                    datagram[0] = (byte)(headerLen & 0xFF);
                    datagram[1] = (byte)((headerLen >> 8) & 0xFF);
                    Buffer.BlockCopy(headerBytes, 0, datagram, 2, headerLen);
                    Buffer.BlockCopy(item.Bgr, c * payloadSize, datagram, 2 + headerLen, payloadLen);

                    client.Send(datagram, 2 + headerLen + payloadLen, ep);
                }

                Interlocked.Increment(ref SentFramesCounter);
            }
            finally {
                ArrayPool<byte>.Shared.Return(datagram);
            }
        }

        private long SentFramesCounter;

        /// <summary>Останавливает отправку и закрывает сокет.</summary>
        public void Stop() {
            lock (queueLock) {
                if (stopping) {
                    return;
                }
                stopping = true;
                while (queue.Count > 0) {
                    Frame old = queue.Dequeue();
                    ArrayPool<byte>.Shared.Return(old.Bgr);
                }
                Monitor.PulseAll(queueLock);
            }

            Thread? t = thread;
            thread = null;
            if (t != null && t != Thread.CurrentThread) {
                if (!t.Join(2000)) {
                    CrashLog.Write("udp publisher: join timeout");
                }
            }

            UdpClient? client = udp;
            udp = null;
            client?.Dispose();
        }

        public void Dispose() {
            Stop();
        }
    }

    /// <summary>
    /// UDP LAN интерфейс видеопотока - приёмщик.
    /// Слушает порт, собирает сегменты кадров и отдаёт цельные BGR24-кадры
    /// событием. Неполные/потерянные кадры отбрасываются: публикуется только
    /// целиком принятый кадр, задержка не накапливается.
    /// </summary>
    public sealed class UdpLanVideoReceiver : IDisposable {

        private const int MaxIncompleteFrames = 16;

        private sealed class Assembly {
            public byte[][] Chunks;
            public ushort Count;
            public ushort Received;
            public ushort Width;
            public ushort Height;
            public long CaptureTicks;
        }

        private readonly object lockObj = new();
        private readonly System.Collections.Generic.Dictionary<ulong, Assembly> incomplete = new();
        private UdpClient? udp;
        private Thread? thread;
        private volatile bool stopping;

        /// <summary>Цельный кадр принят (вызывается на потоке приёма).</summary>
        public event Action<UdpLanVideoFrame>? FrameReceived;

        public long ReceivedFrames => Interlocked.Read(ref ReceivedFramesCounter);
        public long LostFrames => Interlocked.Read(ref LostFramesCounter);
        public bool IsRunning => thread != null;

        public void Start(int port) {
            udp = new UdpClient(port);
            // Крупный приёмный буфер: кадр 1080p - тысячи сегментов всплеском,
            // маленький буфер сокета терял бы их (неполные кадры).
            udp.Client.ReceiveBufferSize = 8 * 1024 * 1024;
            thread = new Thread(ReceiveLoop) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "UdpLanVideoReceiver"
            };
            thread.Start();
        }

        private void ReceiveLoop() {
            IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);

            try {
                while (!stopping) {
                    UdpClient client = udp;
                    if (client == null) {
                        break;
                    }

                    byte[] buffer;
                    try {
                        buffer = client.Receive(ref remote);
                    }
                    catch (SocketException) {
                        break; // сокет закрыт при остановке
                    }

                    if (buffer.Length < 2) {
                        continue;
                    }

                    // [2 байта: длина MemoryPack-заголовка][заголовок][payload]
                    int headerLen = buffer[0] | (buffer[1] << 8);
                    if (headerLen <= 0 || buffer.Length < 2 + headerLen) {
                        continue;
                    }

                    UdpVideoChunkHeader header;
                    try {
                        header = MemoryPackSerializer.Deserialize<UdpVideoChunkHeader>(
                            new ReadOnlySpan<byte>(buffer, 2, headerLen));
                    }
                    catch (Exception ex) {
                        CrashLog.Write("udp receiver header: " + ex);
                        continue;
                    }

                    if (header.Magic != 0x4348564d) {
                        continue;
                    }

                    int payloadLen = buffer.Length - 2 - headerLen;
                    if (payloadLen <= 0) {
                        continue;
                    }

                    HandleChunk(header, buffer, 2 + headerLen, payloadLen);
                }
            }
            catch (Exception ex) {
                CrashLog.Write("udp receiver loop: " + ex);
            }
            finally {
                UdpClient? client = udp;
                udp = null;
                client?.Dispose();
            }
        }

        private void HandleChunk(UdpVideoChunkHeader header, byte[] buffer, int payloadOffset, int payloadLen) {
            Assembly assembly;
            bool complete = false;

            lock (lockObj) {
                if (!incomplete.TryGetValue(header.FrameId, out Assembly? existing)) {
                    if (incomplete.Count >= MaxIncompleteFrames) {
                        // Отстали/теряем: выкидываем самый старый недобранный кадр.
                        ulong oldest = ulong.MaxValue;
                        foreach (ulong key in incomplete.Keys) {
                            if (key < oldest) {
                                oldest = key;
                            }
                        }
                        incomplete.Remove(oldest);
                        Interlocked.Increment(ref LostFramesCounter);
                    }
                    existing = new Assembly {
                        Chunks = new byte[header.ChunkCount][]
                    };
                    existing.Width = header.Width;
                    existing.Height = header.Height;
                    existing.Count = header.ChunkCount;
                    existing.CaptureTicks = header.CaptureTicks;
                    incomplete[header.FrameId] = existing;
                }
                assembly = existing;

                if (header.ChunkIndex < assembly.Chunks.Length && assembly.Chunks[header.ChunkIndex] == null) {
                    byte[] chunk = new byte[payloadLen];
                    Buffer.BlockCopy(buffer, payloadOffset, chunk, 0, payloadLen);
                    assembly.Chunks[header.ChunkIndex] = chunk;
                    assembly.Received++;
                }

                if (assembly.Received >= assembly.Count) {
                    incomplete.Remove(header.FrameId);
                    complete = true;
                }
            }

            if (!complete) {
                return;
            }

            int total = assembly.Width * assembly.Height * 3;
            byte[] frame = new byte[total];
            int filled = 0;
            for (int i = 0; i < assembly.Chunks.Length; i++) {
                byte[] chunk = assembly.Chunks[i];
                if (chunk == null) {
                    continue;
                }
                Buffer.BlockCopy(chunk, 0, frame, filled, chunk.Length);
                filled += chunk.Length;
            }

            Interlocked.Increment(ref ReceivedFramesCounter);
            UdpLanVideoFrame frameObj = new UdpLanVideoFrame(frame, assembly.Width, assembly.Height, header.FrameId, assembly.CaptureTicks);

            try {
                FrameReceived?.Invoke(frameObj);
            }
            catch (Exception ex) {
                CrashLog.Write("udp receiver frame: " + ex);
            }
        }

        private long ReceivedFramesCounter;
        private long LostFramesCounter;

        public void Stop() {
            lock (lockObj) {
                if (stopping) {
                    return;
                }
                stopping = true;
                incomplete.Clear();
            }

            Thread? t = thread;
            thread = null;
            if (t != null && t != Thread.CurrentThread) {
                if (!t.Join(2000)) {
                    CrashLog.Write("udp receiver: join timeout");
                }
            }

            UdpClient? client = udp;
            udp = null;
            client?.Dispose();
        }

        public void Dispose() {
            Stop();
        }
    }
}