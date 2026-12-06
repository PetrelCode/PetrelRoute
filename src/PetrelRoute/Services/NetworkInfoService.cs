using System.Net.NetworkInformation;
using System.Net.Sockets;
using PetrelRoute.Interop;
using PetrelRoute.Models;

namespace PetrelRoute.Services;

/// <summary>枚举网卡并附加默认路由信息。</summary>
public sealed class NetworkInfoService
{
    private static readonly string[] VirtualKeywords =
    {
        "hyper-v", "virtual", "vmware", "virtualbox", "tap-", "wintun", "wireguard",
        "tailscale", "zerotier", "docker", "loopback", "bluetooth", "npcap",
        "wan miniport", "vpn", "pseudo", "tunnel"
    };

    private readonly object _cacheLock = new();
    private List<NicInfo>? _cached;
    private DateTime _cachedAt = DateTime.MinValue;

    /// <summary>短时缓存版，供 DNS 代理这类高频调用方使用。</summary>
    public List<NicInfo> GetNicsCached(int seconds = 5)
    {
        lock (_cacheLock)
        {
            if (_cached is not null && (DateTime.UtcNow - _cachedAt).TotalSeconds < seconds)
                return _cached;
            _cached = GetNics();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    public List<NicInfo> GetNics()
    {
        List<IpForward.RawRoute> routes;
        try { routes = IpForward.ReadRoutes(); }
        catch { routes = new List<IpForward.RawRoute>(); }

        List<IpForward.RawRoute> routesV6;
        try { routesV6 = IpForward.ReadRoutes(IpForward.AF_INET6); }
        catch { routesV6 = new List<IpForward.RawRoute>(); }

        var list = new List<NicInfo>();

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); }
            catch { continue; }

            var index = 0;
            try
            {
                var v4Props = props.GetIPv4Properties();
                if (v4Props is not null) index = v4Props.Index;
            }
            catch { /* 未配置 IPv4 */ }

            var v4 = new List<string>();
            var v6 = new List<string>();
            try
            {
                foreach (var ua in props.UnicastAddresses)
                {
                    var s = ua.Address.ToString();
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        if (!s.StartsWith("169.254.")) v4.Add(s);
                    }
                    else if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        if (!ua.Address.IsIPv6LinkLocal) v6.Add(s);
                    }
                }
            }
            catch { }

            var gateway = "";
            try
            {
                foreach (var g in props.GatewayAddresses)
                {
                    if (g.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var s = g.Address.ToString();
                    if (s == "0.0.0.0") continue;
                    gateway = s;
                    break;
                }
            }
            catch { }

            var dns = new List<string>();
            try
            {
                foreach (var d in props.DnsAddresses)
                {
                    if (d.AddressFamily != AddressFamily.InterNetwork) continue;
                    var s = d.ToString();
                    if (s == "127.0.0.1" || s == "0.0.0.0") continue;
                    dns.Add(s);
                }
            }
            catch { }

            var defaultRoute = index > 0
                ? routes.FirstOrDefault(r => r.PrefixLength == 0 && r.InterfaceIndex == (uint)index)
                : null;

            // IPv6 默认网关：优先取路由表里的默认路由，其次回落到网卡属性
            var defaultRouteV6 = index > 0
                ? routesV6.FirstOrDefault(r => r.PrefixLength == 0 && r.InterfaceIndex == (uint)index)
                : null;

            var gatewayV6 = defaultRouteV6?.NextHop.ToString() ?? "";
            if (gatewayV6.Length == 0)
            {
                try
                {
                    foreach (var g in props.GatewayAddresses)
                    {
                        if (g.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                        gatewayV6 = g.Address.ToString();
                        break;
                    }
                }
                catch { }
            }

            var description = ni.Description ?? "";
            var name = ni.Name ?? "";
            var isVirtual = VirtualKeywords.Any(k =>
                description.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                name.Contains(k, StringComparison.OrdinalIgnoreCase));

            list.Add(new NicInfo(
                Index: index,
                Guid: ni.Id,
                Name: name,
                Description: description,
                Type: ni.NetworkInterfaceType.ToString(),
                Status: ni.OperationalStatus.ToString(),
                SpeedBps: ni.Speed > 0 ? ni.Speed : 0,
                IPv4: v4.ToArray(),
                IPv6: v6.ToArray(),
                Gateway: gateway,
                GatewayV6: gatewayV6,
                Dns: dns.ToArray(),
                InterfaceMetric: index > 0 ? (int)IpForward.GetInterfaceMetric((uint)index) : 0,
                DefaultRouteMetric: defaultRoute?.Metric ?? 0,
                PrimaryIPv4: v4.FirstOrDefault() ?? "",
                PrimaryIPv6: v6.FirstOrDefault() ?? "",
                IsVirtual: isVirtual));
        }

        return list
            .OrderBy(n => n.IsVirtual ? 1 : 0)
            .ThenBy(n => n.EffectiveMetric)
            .ToList();
    }

    public NicInfo? FindByGuid(string guid)
        => GetNics().FirstOrDefault(n => string.Equals(n.Guid, guid, StringComparison.OrdinalIgnoreCase));

}
