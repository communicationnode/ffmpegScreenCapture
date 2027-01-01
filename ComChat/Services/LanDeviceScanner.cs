using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ComChat.Services;

/// <summary>
/// Устройство в локальной сети (результат сканирования для выбора адреса VLC).
/// </summary>
public sealed class LanDeviceInfo {

    public string Address { get; init; } = "";
    public string Mac { get; init; } = "";
    public string HostName { get; init; } = "";
    public string InterfaceName { get; init; } = "";

    public string Display {
        get {
            string host = string.IsNullOrEmpty(HostName) ? "—" : HostName;
            string mac = string.IsNullOrEmpty(Mac) ? "—" : Mac;
            return $"{Address}   {host}   {mac}   [{InterfaceName}]";
        }
    }
}

/// <summary>
/// Скан LAN-устройств в подсетях активных IPv4-интерфейсов:
/// ping-sweep (/24 вокруг своего адреса) + таблица ARP (GetIpNetTable),
/// затем обратный DNS для имён (с коротким таймаутом).
/// Устройства, игнорирующие ICMP, всё равно видны по ARP-записи.
/// </summary>
public sealed class LanDeviceScanner {

    private sealed class ScanTarget {
        public IPAddress BaseNetwork = IPAddress.None;
        public string InterfaceName = "";
        public IPAddress OwnAddress = IPAddress.None;
        public int PrefixLength;
    }

    private sealed class ScanHost {
        public string Address = "";
        public byte[] Bytes = Array.Empty<byte>();
        public string InterfaceName = "";
    }

    public async Task<List<LanDeviceInfo>> ScanAsync(CancellationToken ct = default) {
        List<ScanTarget> targets = GetScanTargets();
        List<ScanHost> hosts = BuildHosts(targets);

        ConcurrentDictionary<string, string> alive = new ConcurrentDictionary<string, string>();

        using (SemaphoreSlim gate = new SemaphoreSlim(64)) {
            List<Task> tasks = new List<Task>(hosts.Count);
            foreach (ScanHost host in hosts) {
                ct.ThrowIfCancellationRequested();
                tasks.Add(Task.Run(async () => {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try {
                        using Ping ping = new Ping();
                        PingReply reply = await ping.SendPingAsync(host.Address, 350).ConfigureAwait(false);
                        if (reply.Status == IPStatus.Success) {
                            alive[host.Address] = host.InterfaceName;
                        }
                    }
                    catch {
                        // ICMP может быть запрещён - устройство доберём из ARP.
                    }
                    finally {
                        gate.Release();
                    }
                }, ct));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        Dictionary<string, string> arp = ReadArpTable();

        // В устройства попадают все хосты подсети, на которые есть ARP-запись
        // (ответили на ARP = устройство в сети), либо ответившие на ping.
        List<ScanHost> found = new List<ScanHost>();
        foreach (ScanHost host in hosts) {
            if (alive.ContainsKey(host.Address) || arp.ContainsKey(host.Address)) {
                found.Add(host);
            }
        }

        // Обратный DNS параллельно с коротким таймаутом.
        ConcurrentDictionary<string, string> names = new ConcurrentDictionary<string, string>();
        await Task.WhenAll(found.Select(async h => {
            string name = await ResolveNameAsync(h.Address, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(name)) {
                names[h.Address] = name;
            }
        })).ConfigureAwait(false);

        List<LanDeviceInfo> result = found
            .OrderBy(h => h.Bytes[0])
            .ThenBy(h => h.Bytes[1])
            .ThenBy(h => h.Bytes[2])
            .ThenBy(h => h.Bytes[3])
            .Select(h => new LanDeviceInfo {
                Address = h.Address,
                Mac = arp.TryGetValue(h.Address, out string? mac) ? mac : "",
                HostName = names.TryGetValue(h.Address, out string? name) ? name : "",
                InterfaceName = h.InterfaceName
            })
            .ToList();

        return result;
    }

    private static async Task<string> ResolveNameAsync(string address, CancellationToken ct) {
        try {
            IPHostEntry entry = await Dns.GetHostEntryAsync(address)
                .WaitAsync(TimeSpan.FromMilliseconds(450), ct)
                .ConfigureAwait(false);
            return entry.HostName ?? "";
        }
        catch {
            return "";
        }
    }

    private static List<ScanTarget> GetScanTargets() {
        List<ScanTarget> result = new List<ScanTarget>();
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
                    byte[] ip = ua.Address.GetAddressBytes();
                    byte[] mask = ua.IPv4Mask.GetAddressBytes();
                    if (ip.Length != 4 || mask.Length != 4) {
                        continue;
                    }
                    if (ip[0] == 127 || (ip[0] == 169 && ip[1] == 254)) {
                        continue;
                    }
                    int prefix = 0;
                    foreach (byte b in mask) {
                        for (int bit = 7; bit >= 0; bit--) {
                            if ((b & (1 << bit)) != 0) {
                                prefix++;
                            }
                        }
                    }
                    if (prefix < 22) {
                        continue; // слишком широкая подсеть, пропускаем
                    }
                    result.Add(new ScanTarget {
                        BaseNetwork = new IPAddress(new[] { ip[0], ip[1], ip[2], (byte)0 }),
                        InterfaceName = ni.Name,
                        OwnAddress = ua.Address,
                        PrefixLength = prefix
                    });
                }
            }
        }
        catch (Exception ex) {
            CrashLog.Write("lan scan interfaces: " + ex);
        }
        return result;
    }

    private static List<ScanHost> BuildHosts(List<ScanTarget> targets) {
        List<ScanHost> hosts = new List<ScanHost>();
        HashSet<string> seen = new HashSet<string>();
        foreach (ScanTarget target in targets) {
            byte[] b = target.BaseNetwork.GetAddressBytes();
            for (int last = 1; last <= 254; last++) {
                byte[] ip = new[] { b[0], b[1], b[2], (byte)last };
                string address = new IPAddress(ip).ToString();
                if (address == target.OwnAddress.ToString()) {
                    continue;
                }
                if (seen.Add(address)) {
                    hosts.Add(new ScanHost {
                        Address = address,
                        Bytes = ip,
                        InterfaceName = target.InterfaceName
                    });
                }
            }
        }
        return hosts;
    }

    // ----------------------------------------------------------------
    // ARP-таблица (iphlpapi!GetIpNetTable)
    // ----------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPNETROW {
        public uint dwIndex;
        public uint dwPhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] bPhysAddr;
        public uint dwAddr;
        public uint dwType;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    private static Dictionary<string, string> ReadArpTable() {
        Dictionary<string, string> result = new Dictionary<string, string>();
        try {
            int size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 4) {
                return result;
            }
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try {
                if (GetIpNetTable(buffer, ref size, false) != 0) {
                    return result;
                }
                int count = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, 4);
                int rowSize = Marshal.SizeOf<MIB_IPNETROW>();
                for (int i = 0; i < count; i++, rowPtr = IntPtr.Add(rowPtr, rowSize)) {
                    MIB_IPNETROW row = Marshal.PtrToStructure<MIB_IPNETROW>(rowPtr);
                    if (row.dwType == 2 || row.bPhysAddr == null || row.dwPhysAddrLen < 6) {
                        continue; // 2 = invalid
                    }
                    byte[] mac = new byte[6];
                    Array.Copy(row.bPhysAddr, mac, 6);
                    bool allZero = true;
                    bool allOnes = true;
                    foreach (byte b in mac) {
                        if (b != 0) allZero = false;
                        if (b != 0xFF) allOnes = false;
                    }
                    if (allZero || allOnes) {
                        continue;
                    }
                    IPAddress ip = new IPAddress(BitConverter.GetBytes(row.dwAddr));
                    result[ip.ToString()] = string.Join(":", mac.Select(x => x.ToString("X2")));
                }
            }
            finally {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex) {
            CrashLog.Write("lan scan arp: " + ex);
        }
        return result;
    }
}
