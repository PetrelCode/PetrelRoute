using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PetrelRoute.Interop;

/// <summary>
/// iphlpapi 的路由表操作，IPv4 / IPv6 双栈。
/// 结构体布局按 Windows SDK 的 MIB_IPFORWARD_ROW2 定义，总大小必须为 104 字节。
/// </summary>
public static class IpForward
{
    public const int AF_INET = 2;
    public const int AF_INET6 = 23;

    public const uint NO_ERROR = 0;
    public const uint ERROR_ACCESS_DENIED = 5;
    public const uint ERROR_OBJECT_ALREADY_EXISTS = 5010;
    public const uint ERROR_NOT_FOUND = 1168;

    private const int MIB_IPPROTO_NETMGMT = 3;
    private const int NL_ROUTE_ORIGIN_MANUAL = 0;
    private const uint INFINITE_LIFETIME = 0xFFFFFFFF;

    /// <summary>SOCKADDR_INET：IPv4 用 V4（偏移 4），IPv6 用 V6_*（偏移 8 起 16 字节）。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    internal struct SockaddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(2)] public ushort Port;
        [FieldOffset(4)] public uint V4;
        [FieldOffset(8)] public uint V6_0;
        [FieldOffset(12)] public uint V6_1;
        [FieldOffset(16)] public uint V6_2;
        [FieldOffset(20)] public uint V6_3;
        [FieldOffset(24)] public uint ScopeId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IpAddressPrefix
    {
        public SockaddrInet Prefix;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IpAddressPrefix DestinationPrefix;
        public SockaddrInet NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public int Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public int Origin;
    }

    [StructLayout(LayoutKind.Explicit, Size = 176)]
    internal struct MibIpInterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong InterfaceLuid;
        [FieldOffset(16)] public uint InterfaceIndex;
        [FieldOffset(148)] public uint Metric;
        [FieldOffset(152)] public uint NlMtu;
        [FieldOffset(156)] public byte Connected;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CreateIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint DeleteIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);

    public static int RowSize => Marshal.SizeOf<MibIpForwardRow2>();

    // ---------------------------------------------------------------- 地址转换

    private static SockaddrInet ToSockaddr(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return new SockaddrInet
            {
                Family = AF_INET,
                V4 = BitConverter.ToUInt32(ip.GetAddressBytes(), 0)
            };
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return new SockaddrInet
            {
                Family = AF_INET6,
                V6_0 = BitConverter.ToUInt32(b, 0),
                V6_1 = BitConverter.ToUInt32(b, 4),
                V6_2 = BitConverter.ToUInt32(b, 8),
                V6_3 = BitConverter.ToUInt32(b, 12),
                ScopeId = (uint)ip.ScopeId
            };
        }

        throw new ArgumentException($"不支持的地址族: {ip.AddressFamily}", nameof(ip));
    }

    private static IPAddress FromSockaddr(SockaddrInet sa)
    {
        if (sa.Family == AF_INET)
            return new IPAddress(BitConverter.GetBytes(sa.V4));

        if (sa.Family == AF_INET6)
        {
            var b = new byte[16];
            BitConverter.GetBytes(sa.V6_0).CopyTo(b, 0);
            BitConverter.GetBytes(sa.V6_1).CopyTo(b, 4);
            BitConverter.GetBytes(sa.V6_2).CopyTo(b, 8);
            BitConverter.GetBytes(sa.V6_3).CopyTo(b, 12);
            return sa.ScopeId > 0 ? new IPAddress(b, sa.ScopeId) : new IPAddress(b);
        }

        return IPAddress.Any;
    }

    // ---------------------------------------------------------------- 读取

    public static List<RawRoute> ReadRoutes() => ReadRoutes(AF_INET);

    public static List<RawRoute> ReadRoutes(int family)
    {
        var result = new List<RawRoute>();
        var err = GetIpForwardTable2((ushort)family, out var table);
        if (err != NO_ERROR) throw new Win32Exception((int)err, "GetIpForwardTable2 失败");

        try
        {
            var count = Marshal.ReadInt32(table);
            var size = Marshal.SizeOf<MibIpForwardRow2>();
            var cursor = IntPtr.Add(table, 8); // ULONG NumEntries + 8 字节对齐填充
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpForwardRow2>(cursor);
                result.Add(new RawRoute(
                    FromSockaddr(row.DestinationPrefix.Prefix),
                    row.DestinationPrefix.PrefixLength,
                    FromSockaddr(row.NextHop),
                    row.InterfaceIndex,
                    row.Metric,
                    row.Protocol));
                cursor = IntPtr.Add(cursor, size);
            }
        }
        finally
        {
            FreeMibTable(table);
        }

        return result;
    }

    /// <summary>IPv4 + IPv6 全量路由。</summary>
    public static List<RawRoute> ReadAllRoutes()
    {
        var all = new List<RawRoute>();
        foreach (var f in new[] { AF_INET, AF_INET6 })
        {
            try { all.AddRange(ReadRoutes(f)); }
            catch { /* 某个协议族不可用时忽略 */ }
        }
        return all;
    }

    public static RawRoute? FindDefaultRoute(uint interfaceIndex)
        => ReadRoutes().FirstOrDefault(r => r.PrefixLength == 0 && r.InterfaceIndex == interfaceIndex);

    public static RawRoute? FindDefaultRouteV6(uint interfaceIndex)
        => ReadRoutes(AF_INET6).FirstOrDefault(r => r.PrefixLength == 0 && r.InterfaceIndex == interfaceIndex);

    public static uint GetInterfaceMetric(uint interfaceIndex)
    {
        try
        {
            var row = new MibIpInterfaceRow { Family = AF_INET, InterfaceIndex = interfaceIndex };
            return GetIpInterfaceEntry(ref row) == NO_ERROR ? row.Metric : 0;
        }
        catch { return 0; }
    }

    // ---------------------------------------------------------------- 写入

    /// <summary>新增路由（自动识别 v4/v6）。已存在返回 false。</summary>
    public static bool TryAdd(IPAddress destination, int prefixLength, IPAddress nextHop, uint interfaceIndex, int metric)
    {
        var row = new MibIpForwardRow2
        {
            InterfaceLuid = 0,
            InterfaceIndex = interfaceIndex,
            DestinationPrefix = new IpAddressPrefix
            {
                Prefix = ToSockaddr(destination),
                PrefixLength = (byte)prefixLength
            },
            NextHop = ToSockaddr(nextHop),
            SitePrefixLength = 0,
            ValidLifetime = INFINITE_LIFETIME,
            PreferredLifetime = INFINITE_LIFETIME,
            Metric = (uint)Math.Max(0, metric),
            Protocol = MIB_IPPROTO_NETMGMT,
            Loopback = 0,
            AutoconfigureAddress = 0,
            Publish = 0,
            Immortal = 1,
            Age = 0,
            Origin = NL_ROUTE_ORIGIN_MANUAL
        };

        var err = CreateIpForwardEntry2(ref row);
        return err switch
        {
            NO_ERROR => true,
            ERROR_OBJECT_ALREADY_EXISTS => false,
            _ => throw new Win32Exception((int)err, $"CreateIpForwardEntry2 失败 (0x{err:X})")
        };
    }

    /// <summary>删除路由。找不到返回 false。</summary>
    public static bool TryDelete(IPAddress destination, int prefixLength, uint interfaceIndex)
    {
        var family = destination.AddressFamily == AddressFamily.InterNetworkV6 ? AF_INET6 : AF_INET;

        var target = ReadRoutes(family).FirstOrDefault(r =>
            r.InterfaceIndex == interfaceIndex &&
            r.PrefixLength == prefixLength &&
            r.Destination.Equals(destination));

        if (target is null) return false;

        var row = new MibIpForwardRow2
        {
            InterfaceLuid = 0,
            InterfaceIndex = target.InterfaceIndex,
            DestinationPrefix = new IpAddressPrefix
            {
                Prefix = ToSockaddr(target.Destination),
                PrefixLength = (byte)target.PrefixLength
            },
            NextHop = ToSockaddr(target.NextHop),
            Metric = target.Metric
        };

        var err = DeleteIpForwardEntry2(ref row);
        return err switch
        {
            NO_ERROR => true,
            ERROR_NOT_FOUND => false,
            _ => throw new Win32Exception((int)err, $"DeleteIpForwardEntry2 失败 (0x{err:X})")
        };
    }

    /// <summary>目标是否与网卡同网段（仅 IPv4；IPv6 一律走网关）。</summary>
    public static bool IsOnLink(IPAddress destination, IPAddress localAddress, int prefixLength)
    {
        if (destination.AddressFamily != AddressFamily.InterNetwork ||
            localAddress.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var d = destination.GetAddressBytes();
        var l = localAddress.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var rem = prefixLength % 8;

        for (var i = 0; i < fullBytes; i++)
            if (d[i] != l[i]) return false;

        if (rem == 0) return true;

        var mask = (byte)(0xFF << (8 - rem));
        return (d[fullBytes] & mask) == (l[fullBytes] & mask);
    }

    public sealed record RawRoute(
        IPAddress Destination,
        int PrefixLength,
        IPAddress NextHop,
        uint InterfaceIndex,
        uint Metric,
        int Protocol)
    {
        public string Cidr => $"{Destination}/{PrefixLength}";
        public bool IsV6 => Destination.AddressFamily == AddressFamily.InterNetworkV6;
        public override string ToString() => $"{Cidr} -> {NextHop} (if {InterfaceIndex}, metric {Metric})";
    }
}
