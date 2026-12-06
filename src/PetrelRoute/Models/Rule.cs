namespace PetrelRoute.Models;

/// <summary>一条路由规则：目标 → 指定网卡。</summary>
public sealed class Rule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public bool Enabled { get; set; } = true;

    /// <summary>cidr / ip</summary>
    public string Type { get; set; } = "cidr";

    /// <summary>目标，例如 30.0.16.3 或 10.0.0.0/8</summary>
    public string Value { get; set; } = "";

    /// <summary>目标网卡的 GUID，跨重启稳定</summary>
    public string NicGuid { get; set; } = "";

    /// <summary>网卡显示名，仅用于展示，网卡消失时仍能看出原本指向谁</summary>
    public string NicName { get; set; } = "";

    /// <summary>通配符规则额外要解析的具体子域，逗号或分号分隔。例：gitlab.a.com, jira.a.com</summary>
    public string ExtraHosts { get; set; } = "";

    public int Metric { get; set; } = 1;

    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>把 Value 规范化：域名规则返回小写域名，IP 规则返回 CIDR。</summary>
    public (string Value, string? Error) Normalize()
    {
        var raw = (Value ?? "").Trim();
        if (raw.Length == 0) return ("", "目标为空");

        if (Type == "domain")
        {
            var d = Services.Dns.DomainMatcher.Normalize(raw);
            if (!Services.Dns.DomainMatcher.IsDomainPattern(d))
                return ("", $"不是合法的域名: {raw}");
            return (d, null);
        }

        var slash = raw.IndexOf('/');
        string ipPart;
        int prefixLength;
        if (slash < 0)
        {
            ipPart = raw;
            prefixLength = 32;
        }
        else
        {
            ipPart = raw[..slash];
            if (!int.TryParse(raw[(slash + 1)..], out prefixLength) || prefixLength < 0 || prefixLength > 32)
                return ("", $"前缀长度非法: {raw}");
        }

        if (!System.Net.IPAddress.TryParse(ipPart, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return ("", $"不是合法的 IPv4 地址: {ipPart}");

        var bytes = ip.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var rem = prefixLength % 8;
        for (var i = 0; i < 4; i++)
        {
            if (i < fullBytes) continue;
            if (i == fullBytes && rem > 0)
            {
                bytes[i] &= (byte)(0xFF << (8 - rem));
                continue;
            }
            bytes[i] = 0;
        }

        return ($"{new System.Net.IPAddress(bytes)}/{prefixLength}", null);
    }
}
