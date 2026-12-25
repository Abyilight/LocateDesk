using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LocateDesk;

// A directly connected private IPv4 network. Never derive targets from a browser request.
internal sealed record WindowsLan(int Index, IPAddress Address, int Prefix, IPAddress Gateway, bool GatewayDns)
{
    private static uint Number(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
    internal static bool Private(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork &&
        ip.GetAddressBytes() is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..];
    private static bool SameNetwork(IPAddress a, IPAddress b, int bits) =>
        (Number(a) >> (32 - bits)) == (Number(b) >> (32 - bits));

    // Only check already known, directly attached hosts on this interface.
    public bool IsPeer(IPAddress ip)
    {
        if (!Private(ip) || !SameNetwork(Address, ip, Prefix) || ip.Equals(Gateway) || ip.Equals(Address)) return false;
        uint hostMask = uint.MaxValue >> Prefix;
        uint host = Number(ip) & hostMask;
        return host != 0 && host != hostMask;
    }

    public static WindowsLan? Select(string preferredAddress)
    {
        var choices = new List<WindowsLan>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !nic.Supports(NetworkInterfaceComponent.IPv4) ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                continue;
            var info = nic.GetIPProperties();
            foreach (var gate in info.GatewayAddresses.Select(x => x.Address).Where(Private))
            foreach (var local in info.UnicastAddresses.Where(x => Private(x.Address) && x.PrefixLength is >= 8 and <= 30))
            {
                if (SameNetwork(gate, local.Address, local.PrefixLength))
                    choices.Add(new(info.GetIPv4Properties().Index, local.Address, local.PrefixLength, gate,
                        info.DnsAddresses.Contains(gate)));
            }
        }
        // Do not switch to another LAN if the configured private interface goes away.
        if (IPAddress.TryParse(preferredAddress, out var preferred) && Private(preferred))
            choices.RemoveAll(lan => !lan.Address.Equals(preferred));
        return choices.OrderByDescending(x => x.GatewayDns).FirstOrDefault();
    }

    // DNS queries go to the gateway only. Limit a refresh to the server's own /24 or smaller subnet.
    public IEnumerable<IPAddress> LocalNames()
    {
        var bytes = Address.GetAddressBytes();
        int size = 1 << Math.Min(8, 32 - Prefix);
        int start = bytes[3] / size * size;
        for (int i = start + 1; i < start + size - 1; i++)
        {
            bytes[3] = (byte)i;
            yield return new IPAddress(bytes);
        }
    }

    // Windows IP Helper MIB_IPNET_TABLE2.
    [StructLayout(LayoutKind.Sequential, Size = 28)]
    private struct SocketAddressInet
    {
        public ushort Family, Port;
        public uint IPv4;

        public SocketAddressInet(IPAddress ip)
        {
            Family = (ushort)AddressFamily.InterNetwork;
            IPv4 = BitConverter.ToUInt32(ip.GetAddressBytes());
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Neighbor
    {
        public SocketAddressInet Address;
        public uint InterfaceIndex;
        public ulong InterfaceLuid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] PhysicalAddress;
        public uint PhysicalAddressLength, State;
        public byte Flags;
        public uint ReachabilityTime;

        public readonly string? Mac => PhysicalAddressLength == 6 && (PhysicalAddress[0] & 1) == 0 &&
            PhysicalAddress.AsSpan(0, 6).ContainsAnyExcept((byte)0) ? Convert.ToHexString(PhysicalAddress, 0, 6) : null;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NeighborTable { public uint Count; public Neighbor First; }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpNetTable2(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ResolveIpNetEntry2(ref Neighbor row, ref SocketAddressInet source);

    public readonly record struct Link(bool Reachable, string? Mac);

    // ResolveIpNetEntry2 asks the selected link for a fresh reply, unlike a lookup of a stale cache entry.
    // Called only by the admin inventory, never by the portal, handoff or forwarding paths.
    public string? ConfirmNeighbor(IPAddress ip)
    {
        if (!IsPeer(ip)) return null;
        var source = new SocketAddressInet(Address);
        var row = new Neighbor { Address = new(ip), InterfaceIndex = (uint)Index, PhysicalAddress = new byte[32] };
        return ResolveIpNetEntry2(ref row, ref source) == 0 ? row.Mac : null;
    }

    public Dictionary<IPAddress, Link> Neighbors()
    {
        var result = new Dictionary<IPAddress, Link>();
        if (GetIpNetTable2((ushort)AddressFamily.InterNetwork, out var table) != 0) return result;
        try
        {
            var count = Marshal.ReadInt32(table);
            var first = table + Marshal.OffsetOf<NeighborTable>(nameof(NeighborTable.First)).ToInt32();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<Neighbor>(first + i * Marshal.SizeOf<Neighbor>());
                // Probe, Delay, Stale and Reachable only; ignore multicast, incomplete and static entries.
                if (row.InterfaceIndex != Index || row.State is < 2 or > 5 || row.PhysicalAddressLength == 0 ||
                    (row.PhysicalAddress[0] & 1) != 0) continue;
                var ip = new IPAddress(row.Address.IPv4);
                if (IsPeer(ip)) result[ip] = new(row.State == 5, row.Mac);
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }
}
