namespace PetrelRoute.Models;

/// <summary>网卡快照。</summary>
public sealed record NicInfo(
    int Index,
    string Guid,
    string Name,
    string Description,
    string Type,
    string Status,
    long SpeedBps,
    string[] IPv4,
    string[] IPv6,
    string Gateway,
    string GatewayV6,
    string[] Dns,
    int InterfaceMetric,
    uint DefaultRouteMetric,
    string PrimaryIPv4,
    string PrimaryIPv6,
    bool IsVirtual)
{
    public bool HasGateway => !string.IsNullOrEmpty(Gateway);
    public bool HasGatewayV6 => !string.IsNullOrEmpty(GatewayV6);
    public bool Usable => Status == "Up" && IPv4.Length > 0;

    /// <summary>有效 metric = 接口 metric + 默认路由 metric，越小越优先。</summary>
    public long EffectiveMetric => (InterfaceMetric > 0 ? InterfaceMetric : 0) + DefaultRouteMetric;
}
