using System.Net;
using PetrelRoute.Models;

namespace PetrelRoute.Services.Dns;

/// <summary>
/// 主动预解析：定时用「目标网卡自己的 DNS」去解析规则里的域名，
/// 把结果写进 DomainCache，供 RouteEngine 展开成 /32 路由。
/// 不依赖接管系统 DNS，属于无侵入方案。
/// </summary>
public sealed class DomainResolver : BackgroundService
{
    private readonly RuleStore _store;
    private readonly NetworkInfoService _nics;
    private readonly DomainCache _cache;
    private readonly ILogger<DomainResolver> _log;
    private readonly SemaphoreSlim _wake = new(0, 8);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public DomainResolver(RuleStore store, NetworkInfoService nics, DomainCache cache, ILogger<DomainResolver> log)
    {
        _store = store;
        _nics = nics;
        _cache = cache;
        _log = log;
    }

    public void RequestRefresh()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(1500, ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ResolveAllAsync(ct);
                _cache.Sweep();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "域名预解析失败");
            }

            try { await _wake.WaitAsync(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task ResolveAllAsync(CancellationToken ct = default)
    {
        var rules = _store.All().Where(r => r.Enabled && r.Type == "domain").ToList();
        if (rules.Count == 0) return;

        var nics = _nics.GetNics();

        foreach (var rule in rules)
        {
            if (ct.IsCancellationRequested) return;

            var (value, err) = rule.Normalize();
            if (err is not null) continue;

            var nic = nics.FirstOrDefault(n =>
                string.Equals(n.Guid, rule.NicGuid, StringComparison.OrdinalIgnoreCase));

            foreach (var host in HostsOf(rule, value))
            {
                var (ips, ttl) = await ResolveHostAsync(host, nic, ct);
                if (ips.Count == 0) continue;

                _cache.Record(host, rule.NicGuid, ips, ttl);
                _log.LogDebug("解析 {Host} → {Ips} (ttl {Ttl})", host, string.Join(",", ips), ttl);
            }
        }

        _cache.Save();
    }

    /// <summary>一条域名规则可能对应多个待解析主机：字面域名 + 额外指定的子域。</summary>
    private static IEnumerable<string> HostsOf(Models.Rule rule, string normalized)
    {
        var primary = normalized.TrimStart('*').TrimStart('.');
        if (!string.IsNullOrEmpty(primary)) yield return primary;

        var extras = (rule.ExtraHosts ?? "")
            .Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var raw in extras)
        {
            var h = raw.Trim().TrimEnd('.').ToLowerInvariant();
            if (h.Length == 0) continue;
            if (string.Equals(h, primary, StringComparison.OrdinalIgnoreCase)) continue;
            yield return h;
        }
    }

    /// <summary>解析一个域名，A 与 AAAA 都取。先绑源地址，失败再退回不绑定。</summary>
    public static async Task<(List<string> Ips, int Ttl)> ResolveHostAsync(
        string host, NicInfo? nic, CancellationToken ct, int timeoutMs = 2000)
    {
        var v4 = await QueryTypeAsync(host, DnsPacket.TypeA, nic, ct, timeoutMs);
        var v6 = await QueryTypeAsync(host, DnsPacket.TypeAAAA, nic, ct, timeoutMs);

        var ips = new List<string>();
        ips.AddRange(v4.Ips);
        ips.AddRange(v6.Ips);

        var ttl = int.MaxValue;
        if (v4.Ips.Count > 0) ttl = Math.Min(ttl, v4.Ttl);
        if (v6.Ips.Count > 0) ttl = Math.Min(ttl, v6.Ttl);
        if (ttl == int.MaxValue) ttl = 0;

        return (ips, ttl);
    }

    private static async Task<(List<string> Ips, int Ttl)> QueryTypeAsync(
        string host, ushort qtype, NicInfo? nic, CancellationToken ct, int timeoutMs)
    {
        var query = DnsPacket.BuildQuery(host, qtype, (ushort)Random.Shared.Next(1, 65000));
        var bindLocal = nic is not null && IPAddress.TryParse(nic.PrimaryIPv4, out var b) ? b : null;

        foreach (var upstream in DnsUpstream.ForNic(nic))
        {
            foreach (var bind in new[] { bindLocal, null })
            {
                if (ct.IsCancellationRequested) return (new List<string>(), 0);

                var resp = await DnsTransport.QueryAsync(query, upstream, bind, timeoutMs, ct);
                if (resp is null) continue;

                var (ips, ttl) = DnsPacket.ExtractAddresses(resp);
                if (ips.Count > 0) return (ips, ttl);
            }
        }

        return (new List<string>(), 0);
    }
}
