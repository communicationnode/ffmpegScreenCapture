using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ComChat.Services {

    /// <summary>
    /// Настройки приложения, сохраняемые в
    /// %LocalAppData%\ComChat\settings.json.
    /// Хранит разрешение на дополнительную LAN-трансляцию видеопотока
    /// в формате MPEG-TS over UDP (её слушает VLC: udp://@:42000).
    /// </summary>
    public sealed class LanStreamSettings {

        public const int DefaultPort = 42000;
        public const string BroadcastAddress = "255.255.255.255";

        private sealed class FileModel {
            public bool VlcStreamEnabled { get; set; }
            public string? VlcTargetHost { get; set; }
            public int VlcPort { get; set; } = DefaultPort;
        }

        private readonly object lockObj = new();
        private readonly string filePath;
        private bool vlcStreamEnabled;
        private string vlcTargetHost = "";
        private int vlcPort = DefaultPort;

        /// <summary>Настройка изменилась (подписчик: VideoCatcher).</summary>
        public event Action? Changed;

        public bool VlcStreamEnabled {
            get {
                lock (lockObj) {
                    return vlcStreamEnabled;
                }
            }
        }

        /// <summary>Адрес назначения: пусто/"auto" = broadcast по LAN-интерфейсам,
        /// иначе IP плайера (unicast) или список IP через запятую.</summary>
        public string VlcTargetHost {
            get {
                lock (lockObj) {
                    return vlcTargetHost;
                }
            }
        }

        public int VlcPort {
            get {
                lock (lockObj) {
                    return vlcPort;
                }
            }
        }

        public LanStreamSettings() {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComChat");
            filePath = Path.Combine(dir, "settings.json");
            try {
                if (File.Exists(filePath)) {
                    FileModel? model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(filePath));
                    if (model != null) {
                        vlcStreamEnabled = model.VlcStreamEnabled;
                        vlcTargetHost = model.VlcTargetHost ?? "";
                        vlcPort = NormalizePort(model.VlcPort);
                    }
                }
            }
            catch (Exception ex) {
                CrashLog.Write("settings load: " + ex);
                vlcStreamEnabled = false;
                vlcTargetHost = "";
                vlcPort = DefaultPort;
            }
        }

        public void SetVlcStreamEnabled(bool enabled) {
            bool changed;
            lock (lockObj) {
                changed = vlcStreamEnabled != enabled;
                vlcStreamEnabled = enabled;
                if (changed) {
                    SaveLocked();
                }
            }
            if (changed) {
                RaiseChanged();
            }
        }

        public void SetVlcTarget(string host, int port) {
            string normalizedHost = (host ?? "").Trim();
            int normalizedPort = NormalizePort(port);
            bool changed;
            lock (lockObj) {
                changed = vlcTargetHost != normalizedHost || vlcPort != normalizedPort;
                vlcTargetHost = normalizedHost;
                vlcPort = normalizedPort;
                if (changed) {
                    SaveLocked();
                }
            }
            if (changed) {
                RaiseChanged();
            }
        }

        private static int NormalizePort(int port) {
            return port > 0 && port <= 65535 ? port : DefaultPort;
        }

        private void RaiseChanged() {
            try {
                Changed?.Invoke();
            }
            catch (Exception ex) {
                CrashLog.Write("settings changed: " + ex);
            }
        }

        /// <summary>
        /// Куда слать MPEG-TS. Пусто/auto - directed broadcast каждого активного
        /// IPv4-интерфейса (например 192.168.31.255) + 255.255.255.255.
        /// Заданный адрес - unicast на него (можно список через запятую).
        /// </summary>
        public List<IPEndPoint> ResolveVlcEndpoints() {
            string host;
            int port;
            lock (lockObj) {
                host = vlcTargetHost;
                port = vlcPort;
            }

            List<IPEndPoint> result = new List<IPEndPoint>();
            HashSet<IPAddress> seen = new HashSet<IPAddress>();

            bool auto = string.IsNullOrEmpty(host) || host.Equals("auto", StringComparison.OrdinalIgnoreCase);
            if (!auto) {
                foreach (string part in host.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) {
                    if (IPAddress.TryParse(part.Trim(), out IPAddress? ip) && ip != null) {
                        if (seen.Add(ip)) {
                            result.Add(new IPEndPoint(ip, port));
                        }
                    }
                }
            }

            if (auto || result.Count == 0) {
                try {
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces()) {
                        if (ni.OperationalStatus != OperationalStatus.Up ||
                            ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) {
                            continue;
                        }
                        foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses) {
                            if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) {
                                continue;
                            }
                            byte[] ipBytes = ua.Address.GetAddressBytes();
                            byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                            if (ipBytes.Length != 4 || maskBytes.Length != 4 ||
                                ipBytes[0] == 127 || (ipBytes[0] == 169 && ipBytes[1] == 254)) {
                                continue;
                            }
                            byte[] bcBytes = new byte[4];
                            for (int i = 0; i < 4; i++) {
                                bcBytes[i] = (byte)(ipBytes[i] | (byte)~maskBytes[i]);
                            }
                            IPAddress directed = new IPAddress(bcBytes);
                            if (seen.Add(directed)) {
                                result.Add(new IPEndPoint(directed, port));
                            }
                        }
                    }
                }
                catch (Exception ex) {
                    CrashLog.Write("settings interfaces: " + ex);
                }

                if (seen.Add(IPAddress.Broadcast)) {
                    result.Add(new IPEndPoint(IPAddress.Broadcast, port));
                }
            }

            return result;
        }

        private void SaveLocked() {
            try {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir)) {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(filePath, JsonSerializer.Serialize(new FileModel {
                    VlcStreamEnabled = vlcStreamEnabled,
                    VlcTargetHost = vlcTargetHost,
                    VlcPort = vlcPort
                }));
            }
            catch (Exception ex) {
                CrashLog.Write("settings save: " + ex);
            }
        }
    }
}
