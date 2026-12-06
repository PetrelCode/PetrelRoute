using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using PetrelRoute.Models;

namespace PetrelRoute.Services.Dns;

/// <summary>上游 DNS 选择：优先用目标网卡自己的 DNS，这样解析结果与该线路一致。</summary>
public static class DnsUpstream
{
    private static readonly IPAddress Fallback1 = IPAddress.Parse("223.5.5.5");
    private static readonly IPAddress Fallback2 = IPAddress.Parse("119.29.29.29");

    /// <summary>目标网卡的上游候选列表（DNS → 网关 → 公共）。</summary>
    public static List<IPAddress> ForNic(NicInfo? nic)
    {
        var list = new List<IPAddress>();

        if (nic is not null)
        {
            foreach (var s in nic.Dns)
                if (IPAddress.TryParse(s, out var ip)) list.Add(ip);

            if (nic.HasGateway && IPAddress.TryParse(nic.Gateway, out var gw) && !list.Contains(gw))
                list.Add(gw);
        }

        foreach (var sys in SystemDns()) list.Add(sys);

        if (!list.Contains(Fallback1)) list.Add(Fallback1);
        if (!list.Contains(Fallback2)) list.Add(Fallback2);

        return list;
    }

    public static List<IPAddress> SystemDns()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                try
                {
                    foreach (var d in ni.GetIPProperties().DnsAddresses)
                    {
                        if (d.AddressFamily != AddressFamily.InterNetwork) continue;
                        var s = d.ToString();
                        if (s == "127.0.0.1" || s == "0.0.0.0" || s.StartsWith("169.254.")) continue;
                        if (!list.Contains(d)) list.Add(d);
                    }
                }
                catch { }
            }
        }
        catch { }
        return list;
    }
}
