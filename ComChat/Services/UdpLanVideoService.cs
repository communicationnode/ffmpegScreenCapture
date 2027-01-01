using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace ComChat.Services {

    /// <summary>
    /// Протокол UDP-транспорта видеопотока (v2).
    /// Передаётся не готовый BGR24-кадр, а закодированный H.264 access unit
    /// (Annex-B пакет энкодера), порезанный на фрагменты по MTU.
    /// Заголовок фрагмента фиксированный (40 байт, little-endian), пишется
    /// вручную через BinaryPrimitives: без аллокаций и рефлексии на каждый
    /// фрагмент.
    /// </summary>
    public static class UdpVideoProtocol {
        /// <summary>Байты "CHVM" в little-endian.</summary>
        public const uint Magic = 0x4D564843;
        public const byte Version = 2;
        /// <summary>Формат payload: H.264 Annex-B access unit.</summary>
        public const byte FormatH264 = 1;
        public const byte FlagKeyframe = 1;
        public const int HeaderSize = 40;
        /// <summary>Предел размера одного закодированного пакета (защита от мусора).</summary>
        public const uint MaxPacketBytes = 16 * 1024 * 1024;
    }

    /// <summary>
    /// Заголовок одного UDP-фрагмента.
    /// Разметка (little-endian):
    ///  0: u32 Magic
    ///  4: u8  Version
    ///  5: u8  Format
    ///  6: u8  Flags (bit0 = keyframe)
    ///  7: u8  Reserved
    ///  8: u32 Seq (сквозной номер дейтаграммы)
    /// 12: u64 FrameId (номер закодированного пакета/access unit)
    /// 20: u16 ChunkIndex
    /// 22: u16 ChunkCount
    /// 24: u32 PacketBytes (полный размер закодированного пакета)
    /// 28: u16 ChunkSize (размер полного фрагмента payload)
    /// 30: u16 Reserved2
    /// 32: i64 CaptureTicks (метка захвата источника, Stopwatch)
    /// </summary>
    public struct UdpVideoChunkHeader {
        public uint Magic;
        public byte Version;
        public byte Format;
        public byte Flags;
        public uint Seq;
        public ulong FrameId;
        public ushort ChunkIndex;
        public ushort ChunkCount;
        public uint PacketBytes;
        public ushort ChunkSize;
        public long CaptureTicks;

        public bool IsKeyframe => (Flags & UdpVideoProtocol.FlagKeyframe) != 0;

        public void WriteTo(Span<byte> dst) {
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0), UdpVideoProtocol.Magic);
            dst[4] = UdpVideoProtocol.Version;
            dst[5] = UdpVideoProtocol.FormatH264;
            dst[6] = Flags;
            dst[7] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(8), Seq);
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(12), FrameId);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(20), ChunkIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(22), ChunkCount);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(24), PacketBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(28), ChunkSize);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(30), 0);
            BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(32), CaptureTicks);
        }

        public static bool TryRead(ReadOnlySpan<byte> src, out UdpVideoChunkHeader header) {
            header = default;
            if (src.Length < UdpVideoProtocol.HeaderSize) {
                return false;
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0)) != UdpVideoProtocol.Magic) {
                return false;
            }
            if (src[4] != UdpVideoProtocol.Version || src[5] != UdpVideoProtocol.FormatH264) {
                return false;
            }
            header.Magic = UdpVideoProtocol.Magic;
            header.Version = src[4];
            header.Format = src[5];
            header.Flags = src[6];
            header.Seq = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(8));
            header.FrameId = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(12));
            header.ChunkIndex = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(20));
            header.ChunkCount = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(22));
            header.PacketBytes = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(24));
            header.ChunkSize = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(28));
            header.CaptureTicks = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(32));
            return true;
        }
    }

    /// <summary>Собранный закодированный пакет (H.264 Annex-B access unit).</summary>
    public sealed class UdpLanVideoPacket {
        /// <summary>Данные пакета. Буфер арендован из ArrayPool и валиден
        /// только на время обработчика PacketReceived - подписчик обязан
        /// скопировать данные (LowLatencyH264Decoder.Enqueue так и делает).</summary>
        public readonly byte[] Data;
        public readonly int Length;
        public readonly ulong PacketId;
        public readonly bool Keyframe;
        /// <summary>Локальная Stopwatch-метка момента сборки пакета приёмником
        /// (для расчёта сквозной задержки приём → рендер).</summary>
        public readonly long CaptureTicks;

        public UdpLanVideoPacket(byte[] data, int length, ulong packetId, bool keyframe, long captureTicks) {
            Data = data;
            Length = length;
            PacketId = packetId;
            Keyframe = keyframe;
            CaptureTicks = captureTicks;
        }
    }

    /// <summary>
    /// UDP LAN интерфейс видеопотока - передатчик.
    /// Принимает закодированные H.264 пакеты (Annex-B) от энкодера, режет их
    /// на фрагменты по PayloadSize байт и рассылает UDP-дейтаграммами
    /// (broadcast или unicast) на LAN-порт. Пакет копируется в пул-буфер и
    /// отдаётся фоновому отправителю: поток захвата/энкодера не блокируется.
    /// При переполнении очереди пакеты дропаются (keyframe замещает очередь),
    /// в нумерации FrameId образуется разрыв - приёмник по нему узнаёт о
    /// потере и ждёт следующий keyframe, задержка не накапливается.
    /// </summary>
    public sealed class UdpLanVideoPublisher : IDisposable {

        /// <summary>
        /// Размер полезной нагрузки фрагмента (в пределах MTU Ethernet:
        /// 40 байт заголовка + 1400 payload = 1440 < 1472).
        /// </summary>
        public static int PayloadSize = 1400;

        private const int MaxQueuedPackets = 8;

        private struct Packet {
            public byte[] Data;
            public int Length;
            public ulong FrameId;
            public bool Keyframe;
            public long CaptureTicks;
        }

        private readonly object queueLock = new();
        private readonly Queue<Packet> queue = new();
        private volatile bool stopping;
        private Thread? thread;
        private Socket? socket;
        private IPEndPoint? endpoint;

        private ulong nextFrameId;
        private uint seq;

        private long SentPacketsCounter;
        private long DroppedPacketsCounter;
        private long SentDatagramsCounter;
        private long SentBytesCounter;

        public long SentPackets => Interlocked.Read(ref SentPacketsCounter);
        public long DroppedPackets => Interlocked.Read(ref DroppedPacketsCounter);
        public long SentDatagrams => Interlocked.Read(ref SentDatagramsCounter);
        public long SentBytes => Interlocked.Read(ref SentBytesCounter);
        public bool IsRunning => thread != null;

        /// <summary>
        /// Запуск отправки. host - адрес назначения или "255.255.255.255"
        /// (broadcast внутри подсети). port - UDP-порт приёмника.
        /// </summary>
        public void Start(string host, int port, string? localBind = null) {
            IPAddress address = IPAddress.Broadcast;
            if (IPAddress.TryParse(host, out IPAddress? parsed) && parsed != null) {
                address = parsed;
            }
            endpoint = new IPEndPoint(address, port);

            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.EnableBroadcast = true;
            // Крупный буфер отправки: всплеск фрагментов keyframe не блокирует поток.
            s.SendBufferSize = 4 * 1024 * 1024;
            if (localBind != null && IPAddress.TryParse(localBind, out IPAddress? local) &&
                local != null && local.AddressFamily == AddressFamily.InterNetwork) {
                // Привязка к локальному LAN-адресу: стабильный маршрут.
                s.Bind(new IPEndPoint(local, 0));
            }
            socket = s;

            thread = new Thread(SendLoop) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "UdpLanVideoPublisher"
            };
            thread.Start();
        }

        /// <summary>
        /// Пакет энкодера по указателю (поток захвата): копирует данные в
        /// пул-буфер и ставит в очередь отправки. Никогда не блокируется.
        /// </summary>
        public void Publish(IntPtr data, int length, bool keyframe, long captureTicks) {
            if (stopping || data == IntPtr.Zero || length <= 0) {
                return;
            }
            int size = (int)Math.Min((uint)length, UdpVideoProtocol.MaxPacketBytes);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            Marshal.Copy(data, buffer, 0, size);
            PublishOwned(buffer, size, keyframe, captureTicks);
        }

        /// <summary>Пакет энкодера из массива (копирует в пул-буфер).</summary>
        public void Publish(byte[] data, int length, bool keyframe, long captureTicks) {
            if (stopping || data == null || length <= 0) {
                return;
            }
            int size = Math.Min(length, data.Length);
            size = (int)Math.Min((uint)size, UdpVideoProtocol.MaxPacketBytes);
            if (size <= 0) {
                return;
            }
            byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
            Buffer.BlockCopy(data, 0, buffer, 0, size);
            PublishOwned(buffer, size, keyframe, captureTicks);
        }

        private void PublishOwned(byte[] buffer, int length, bool keyframe, long captureTicks) {
            lock (queueLock) {
                if (stopping) {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return;
                }
                if (queue.Count >= MaxQueuedPackets) {
                    if (keyframe) {
                        // Keyframe важнее накопленного хвоста: чистим очередь.
                        while (queue.Count > 0) {
                            Packet old = queue.Dequeue();
                            ArrayPool<byte>.Shared.Return(old.Data);
                            Interlocked.Increment(ref DroppedPacketsCounter);
                        }
                    }
                    else {
                        // P-пакет без предшественников бесполезен: дропаем,
                        // разрыв FrameId сообщит приёмнику о потере.
                        ArrayPool<byte>.Shared.Return(buffer);
                        Interlocked.Increment(ref DroppedPacketsCounter);
                        nextFrameId++;
                        return;
                    }
                }
                ulong frameId = nextFrameId++;
                queue.Enqueue(new Packet {
                    Data = buffer,
                    Length = length,
                    FrameId = frameId,
                    Keyframe = keyframe,
                    CaptureTicks = captureTicks
                });
                Monitor.Pulse(queueLock);
            }
        }

        private void SendLoop() {
            int headerSize = UdpVideoProtocol.HeaderSize;
            int payloadSize = Math.Clamp(PayloadSize, 1, ushort.MaxValue);
            byte[] datagram = new byte[headerSize + payloadSize];

            try {
                while (true) {
                    Packet item;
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
                        SendPacket(item, datagram, headerSize, payloadSize);
                    }
                    catch (Exception ex) {
                        CrashLog.Write("udp publisher: " + ex);
                    }
                    finally {
                        ArrayPool<byte>.Shared.Return(item.Data);
                    }
                }
            }
            catch (Exception ex) {
                CrashLog.Write("udp publisher loop: " + ex);
            }
        }

        private void SendPacket(Packet item, byte[] datagram, int headerSize, int payloadSize) {
            Socket? s = socket;
            IPEndPoint? ep = endpoint;
            if (s == null || ep == null || item.Length <= 0) {
                return;
            }

            int chunkCount = (item.Length + payloadSize - 1) / payloadSize;
            if (chunkCount <= 0 || chunkCount > ushort.MaxValue) {
                CrashLog.Write("udp publisher: packet too big len=" + item.Length);
                Interlocked.Increment(ref DroppedPacketsCounter);
                return;
            }

            UdpVideoChunkHeader header = new UdpVideoChunkHeader {
                Magic = UdpVideoProtocol.Magic,
                Version = UdpVideoProtocol.Version,
                Format = UdpVideoProtocol.FormatH264,
                Flags = item.Keyframe ? UdpVideoProtocol.FlagKeyframe : (byte)0,
                FrameId = item.FrameId,
                ChunkCount = (ushort)chunkCount,
                PacketBytes = (uint)item.Length,
                ChunkSize = (ushort)payloadSize,
                CaptureTicks = item.CaptureTicks
            };

            for (int c = 0; c < chunkCount; c++) {
                int offset = c * payloadSize;
                int payloadLen = Math.Min(payloadSize, item.Length - offset);

                header.Seq = ++seq;
                header.ChunkIndex = (ushort)c;
                header.WriteTo(datagram.AsSpan(0, headerSize));
                Buffer.BlockCopy(item.Data, offset, datagram, headerSize, payloadLen);

                s.SendTo(datagram.AsSpan(0, headerSize + payloadLen), SocketFlags.None, ep);
                Interlocked.Increment(ref SentDatagramsCounter);
            }

            Interlocked.Add(ref SentBytesCounter, item.Length);
            Interlocked.Increment(ref SentPacketsCounter);
        }

        /// <summary>Останавливает отправку и закрывает сокет.</summary>
        public void Stop() {
            lock (queueLock) {
                if (stopping) {
                    return;
                }
                stopping = true;
                while (queue.Count > 0) {
                    Packet old = queue.Dequeue();
                    ArrayPool<byte>.Shared.Return(old.Data);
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

            Socket? s = socket;
            socket = null;
            s?.Dispose();
        }

        public void Dispose() {
            Stop();
        }
    }

    /// <summary>
    /// UDP LAN интерфейс видеопотока - приёмщик.
    /// Слушает порт, собирает фрагменты в цельные закодированные H.264 пакеты
    /// (Annex-B access unit). Фрагменты копируются сразу в один пул-буфер
    /// пакета по смещению ChunkIndex * ChunkSize - без промежуточных массивов
    /// и без финальной склейки. Готовый пакет отдаётся событием PacketReceived
    /// (декодеру); при потере фрагмента/пакета поднимается PacketLost, чтобы
    /// декодер сбросился до следующего keyframe.
    /// </summary>
    public sealed class UdpLanVideoReceiver : IDisposable {

        private const int MaxIncompleteFrames = 8;

        private sealed class Assembly {
            public byte[]? Data;
            public byte[]? Seen;
            public ushort Count;
            public ushort Received;
            public bool Keyframe;
        }

        private readonly object stateLock = new();
        private readonly Dictionary<ulong, Assembly> incomplete = new();
        private Socket? socket;
        private Thread? thread;
        private volatile bool stopping;

        // Состояние нумерации - трогает только поток приёма.
        private bool haveSeenFrame;
        private bool haveCompleted;
        private ulong lastSeenFrameId;
        private ulong lastCompletedFrameId;

        /// <summary>Цельный закодированный пакет собран (вызывается на потоке приёма).</summary>
        public event Action<UdpLanVideoPacket>? PacketReceived;

        /// <summary>Пакет потерян (не хватило фрагментов или разрыв FrameId).</summary>
        public event Action? PacketLost;

        public long ReceivedPackets => Interlocked.Read(ref ReceivedPacketsCounter);
        public long LostPackets => Interlocked.Read(ref LostPacketsCounter);
        public long ReceivedDatagrams => Interlocked.Read(ref ReceivedDatagramsCounter);
        public long DroppedDatagrams => Interlocked.Read(ref DroppedDatagramsCounter);
        public bool IsRunning => thread != null;

        public void Start(int port) {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // Крупный приёмный буфер: всплеск фрагментов keyframe идёт одним
            // пакетом дейтаграмм, маленький буфер терял бы хвост.
            s.ReceiveBufferSize = 8 * 1024 * 1024;
            s.Bind(new IPEndPoint(IPAddress.Any, port));
            socket = s;

            thread = new Thread(ReceiveLoop) {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "UdpLanVideoReceiver"
            };
            thread.Start();
        }

        private void ReceiveLoop() {
            // Максимальная дейтаграмма: 40 байт заголовка + payload (<= 65535).
            // Реальный размер ~1440, но принимаем с запасом до 64 КБ.
            byte[] buffer = new byte[UdpVideoProtocol.HeaderSize + 65535];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

            try {
                while (!stopping) {
                    Socket? s = socket;
                    if (s == null) {
                        break;
                    }

                    int len;
                    try {
                        len = s.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref remote);
                    }
                    catch (SocketException) {
                        if (stopping) {
                            break;
                        }
                        continue;
                    }
                    catch (ObjectDisposedException) {
                        break;
                    }

                    if (len < UdpVideoProtocol.HeaderSize) {
                        Interlocked.Increment(ref DroppedDatagramsCounter);
                        continue;
                    }

                    if (!UdpVideoChunkHeader.TryRead(buffer.AsSpan(0, len), out UdpVideoChunkHeader header)) {
                        Interlocked.Increment(ref DroppedDatagramsCounter);
                        continue;
                    }

                    Interlocked.Increment(ref ReceivedDatagramsCounter);
                    HandleDatagram(header, buffer, len);
                }
            }
            catch (Exception ex) {
                CrashLog.Write("udp receiver loop: " + ex);
            }
            finally {
                ClearIncomplete();
                Socket? s = socket;
                socket = null;
                s?.Dispose();
            }
        }

        private void HandleDatagram(in UdpVideoChunkHeader header, byte[] buffer, int datagramLength) {
            int payloadLen = datagramLength - UdpVideoProtocol.HeaderSize;

            // Геометрия фрагментации должна быть согласована.
            if (header.PacketBytes == 0 || header.PacketBytes > UdpVideoProtocol.MaxPacketBytes ||
                header.ChunkSize == 0 || header.ChunkCount == 0 || header.ChunkIndex >= header.ChunkCount) {
                Interlocked.Increment(ref DroppedDatagramsCounter);
                return;
            }
            long expectedChunks = ((long)header.PacketBytes + header.ChunkSize - 1) / header.ChunkSize;
            if (expectedChunks != header.ChunkCount) {
                Interlocked.Increment(ref DroppedDatagramsCounter);
                return;
            }
            long offsetL = (long)header.ChunkIndex * header.ChunkSize;
            if (offsetL < 0 || offsetL >= header.PacketBytes) {
                Interlocked.Increment(ref DroppedDatagramsCounter);
                return;
            }
            int expectedLen = (int)Math.Min(header.ChunkSize, header.PacketBytes - offsetL);
            if (payloadLen != expectedLen) {
                Interlocked.Increment(ref DroppedDatagramsCounter);
                return;
            }

            ulong frameId = header.FrameId;
            if (haveCompleted && frameId <= lastCompletedFrameId) {
                return; // запоздавший/дублирующий фрагмент уже собранного пакета
            }

            // Разрыв нумерации = пакет(ы) не дошли целиком.
            if (haveSeenFrame && frameId > lastSeenFrameId) {
                ulong gap = frameId - lastSeenFrameId - 1;
                if (gap > 0) {
                    Interlocked.Add(ref LostPacketsCounter, (long)Math.Min(gap, int.MaxValue));
                    RaisePacketLost();
                }
            }
            if (!haveSeenFrame || frameId > lastSeenFrameId) {
                lastSeenFrameId = frameId;
                haveSeenFrame = true;
            }

            // Более старые недобранные пакеты уже не завершатся (фрагменты
            // идут по порядку): дропаем и сообщаем декодеру о потере.
            if (incomplete.Count > 0) {
                List<ulong>? stale = null;
                foreach (ulong key in incomplete.Keys) {
                    if (key < frameId) {
                        (stale ??= new List<ulong>()).Add(key);
                    }
                }
                if (stale != null) {
                    foreach (ulong key in stale) {
                        Assembly a = incomplete[key];
                        incomplete.Remove(key);
                        ArrayPool<byte>.Shared.Return(a.Data!);
                        a.Data = null;
                        Interlocked.Increment(ref LostPacketsCounter);
                    }
                    RaisePacketLost();
                }
            }

            if (!incomplete.TryGetValue(frameId, out Assembly? assembly)) {
                if (incomplete.Count >= MaxIncompleteFrames) {
                    // Отстали/переупорядочивание: выкидываем самый старый недобранный.
                    ulong oldest = ulong.MaxValue;
                    foreach (ulong key in incomplete.Keys) {
                        if (key < oldest) {
                            oldest = key;
                        }
                    }
                    if (incomplete.Remove(oldest, out Assembly? dropped)) {
                        ArrayPool<byte>.Shared.Return(dropped.Data!);
                        dropped.Data = null;
                        Interlocked.Increment(ref LostPacketsCounter);
                        RaisePacketLost();
                    }
                }
                assembly = new Assembly {
                    Data = ArrayPool<byte>.Shared.Rent((int)header.PacketBytes),
                    Seen = new byte[(header.ChunkCount + 7) >> 3],
                    Count = header.ChunkCount,
                    Keyframe = header.IsKeyframe
                };
                incomplete[frameId] = assembly;
            }

            // Дубли фрагмента не считаем повторно (битовая карта принятых).
            int seenByte = header.ChunkIndex >> 3;
            byte seenMask = (byte)(1 << (header.ChunkIndex & 7));
            byte[] seen = assembly.Seen!;
            if ((seen[seenByte] & seenMask) != 0) {
                return;
            }
            seen[seenByte] |= seenMask;

            Buffer.BlockCopy(buffer, UdpVideoProtocol.HeaderSize, assembly.Data!, (int)offsetL, payloadLen);
            assembly.Received++;
            if (assembly.Received < assembly.Count) {
                return;
            }

            // Пакет собран целиком.
            incomplete.Remove(frameId);
            lastCompletedFrameId = frameId;
            haveCompleted = true;

            byte[] data = assembly.Data!;
            assembly.Data = null;
            assembly.Seen = null;

            long arrivalTicks = Stopwatch.GetTimestamp();
            UdpLanVideoPacket packet = new UdpLanVideoPacket(
                data, (int)header.PacketBytes, frameId, assembly.Keyframe, arrivalTicks);

            Interlocked.Increment(ref ReceivedPacketsCounter);
            try {
                PacketReceived?.Invoke(packet);
            }
            catch (Exception ex) {
                CrashLog.Write("udp receiver packet: " + ex);
            }
            finally {
                ArrayPool<byte>.Shared.Return(data);
            }
        }

        private void ClearIncomplete() {
            foreach (Assembly a in incomplete.Values) {
                if (a.Data != null) {
                    ArrayPool<byte>.Shared.Return(a.Data);
                    a.Data = null;
                }
            }
            incomplete.Clear();
        }

        private void RaisePacketLost() {
            try {
                PacketLost?.Invoke();
            }
            catch (Exception ex) {
                CrashLog.Write("udp receiver lost: " + ex);
            }
        }

        private long ReceivedPacketsCounter;
        private long LostPacketsCounter;
        private long ReceivedDatagramsCounter;
        private long DroppedDatagramsCounter;

        public void Stop() {
            lock (stateLock) {
                if (stopping) {
                    return;
                }
                stopping = true;
            }

            Thread? t = thread;
            thread = null;
            if (t != null && t != Thread.CurrentThread) {
                if (!t.Join(2000)) {
                    CrashLog.Write("udp receiver: join timeout");
                }
            }

            Socket? s = socket;
            socket = null;
            s?.Dispose();
        }

        public void Dispose() {
            Stop();
        }
    }
}
