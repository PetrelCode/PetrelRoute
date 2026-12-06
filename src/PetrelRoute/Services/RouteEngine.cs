using System.Net;
using System.Text.Json;
using PetrelRoute.Interop;
using PetrelRoute.Models;
using PetrelRoute.Services.Dns;

namespace PetrelRoute.Services;

/// <summary>已生效的路由记录，用于崩溃后清理。</summary>
public sealed record ManagedRoute(
    string Cidr, string Destination, int PrefixLength, uint IfIndex, string NextHop, string RuleId, string Kind = "static");

public sealed record SyncReport(
    List<string> Added,
    List<string> Removed,
    List<string> Skipped,
    List<string> Errors,
    List<ManagedRoute> Active)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>规则 → 路由表的同步引擎。这是整个工具的执行层。</summary>
public sealed class RouteEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly NetworkInfoService _nics;
    private readonly RuleStore _store;
    private readonly DomainCache _cache;
    private readonly ILogger<RouteEngine> _log;
    private readonly object _lock = new();

    private System.Threading.Timer? _debounce;
    private volatile bool _stopping;

    public RouteEngine(NetworkInfoService nics, RuleStore store, DomainCache cache, ILogger<RouteEngine> log)
    {
        _nics = nics;
        _store = store;
        _cache = cache;
        _log = log;

        _cache.Changed += () => ScheduleSync();
    }

    /// <summary>合并短时间内的多次变化，避免频繁改路由表。</summary>
    public void ScheduleSync(int delayMs = 600)
    {
        if (_stopping) return;
        lock (_lock)
        {
            if (_stopping) return;
            _debounce ??= new System.Threading.Timer(_ =>
            {
                try { Sync(); }
                catch (Exception ex) { _log.LogWarning(ex, "延迟同步失败"); }
            });
            _debounce.Change(delayMs, Timeout.Infinite);
        }
    }

    // ------------------------------------------------------------ 状态文件

    private List<ManagedRoute> LoadManaged()
    {
        try
        {
            if (!File.Exists(AppPaths.StateFile)) return new List<ManagedRoute>();
            var json = File.ReadAllText(AppPaths.StateFile);
            return JsonSerializer.Deserialize<List<ManagedRoute>>(json, JsonOptions) ?? new List<ManagedRoute>();
        }
        catch { return new List<ManagedRoute>(); }
    }

    private void SaveManaged(List<ManagedRoute> routes)
    {
        AppPaths.Ensure();
        var tmp = AppPaths.StateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(routes, JsonOptions));
        File.Move(tmp, AppPaths.StateFile, overwrite: true);
    }

    public IReadOnlyList<ManagedRoute> GetManaged() => LoadManaged();

    // ------------------------------------------------------------ 同步

    /// <summary>进入关闭流程：此后拒绝一切自动同步，避免清理完又被重新加回去。</summary>
    public void PrepareShutdown()
    {
        _stopping = true;
        lock (_lock) { _debounce?.Dispose(); _debounce = null; }
    }

    public SyncReport Sync()
    {
        lock (_lock)
        {
            if (_stopping)
                return new SyncReport(new(), new(), new(), new(), LoadManaged());

            var added = new List<string>();
            var removed = new List<string>();
            var skipped = new List<string>();
            var errors = new List<string>();

            var nics = _nics.GetNics();
            List<IpForward.RawRoute> table;
            try { table = IpForward.ReadRoutes(); }
            catch (Exception ex)
            {
                errors.Add($"读取路由表失败：{ex.Message}");
                return new SyncReport(added, removed, skipped, errors, LoadManaged());
            }

            var desired = BuildDesired(nics, table, skipped);

            // 1. 撤销不再需要的（只动我们自己加的）
            foreach (var old in LoadManaged())
            {
                var stillWanted = desired.Any(d => d.Cidr == old.Cidr && d.IfIndex == old.IfIndex);
                if (stillWanted) continue;

                try
                {
                    if (IpForward.TryDelete(IPAddress.Parse(old.Destination), old.PrefixLength, old.IfIndex))
                        removed.Add($"{old.Cidr} (if {old.IfIndex})");
                }
                catch (Exception ex)
                {
                    errors.Add($"撤销 {old.Cidr} 失败：{ex.Message}");
                }
            }

            // 2. 新增缺失的
            var active = new List<ManagedRoute>();
            foreach (var d in desired)
            {
                try
                {
                    var ok = IpForward.TryAdd(
                        IPAddress.Parse(d.Destination), d.PrefixLength,
                        IPAddress.Parse(d.NextHop), d.IfIndex, 1);

                    active.Add(d);
                    added.Add(ok
                        ? $"{d.Cidr} → {d.NextHop} (if {d.IfIndex})"
                        : $"{d.Cidr} → {d.NextHop} (if {d.IfIndex}) [已存在]");
                }
                catch (Exception ex)
                {
                    errors.Add($"添加 {d.Cidr} 失败：{ex.Message}");
                }
            }

            SaveManaged(active);
            if (added.Count > 0 || removed.Count > 0 || errors.Count > 0)
            {
                _log.LogInformation("路由同步：新增 {A}，撤销 {R}，跳过 {S}，错误 {E}",
                    added.Count, removed.Count, skipped.Count, errors.Count);
            }

            return new SyncReport(added, removed, skipped, errors, active);
        }
    }

    private List<ManagedRoute> BuildDesired(List<NicInfo> nics, List<IpForward.RawRoute> table, List<string> skipped)
    {
        var desired = new List<ManagedRoute>();
        var seen = new HashSet<string>();

        void AddRoute(string cidr, string dest, int prefixLen, NicInfo nic, string kind)
        {
            var key = $"{cidr}|{nic.Index}";
            if (!seen.Add(key)) return;

            if (!TryResolveNextHop(nic, IPAddress.Parse(dest), table, out var nextHop, out var why))
            {
                skipped.Add($"规则「{cidr}」：{why}");
                return;
            }

            desired.Add(new ManagedRoute(cidr, dest, prefixLen, (uint)nic.Index, nextHop.ToString(), "", kind));
        }

        foreach (var rule in _store.All())
        {
            if (!rule.Enabled) continue;

            var (value, err) = rule.Normalize();
            if (err is not null)
            {
                skipped.Add($"规则「{rule.Value}」：{err}");
                continue;
            }

            var nic = nics.FirstOrDefault(n => string.Equals(n.Guid, rule.NicGuid, StringComparison.OrdinalIgnoreCase));
            if (nic is null)
            {
                skipped.Add($"规则「{value}」：目标网卡已不存在（{rule.NicName}），请重新选择");
                continue;
            }
            if (nic.Index <= 0)
            {
                skipped.Add($"规则「{value}」：网卡「{nic.Name}」未配置 IPv4");
                continue;
            }

            if (rule.Type == "domain")
            {
                var hits = _cache.Live()
                    .Where(e => string.Equals(e.NicGuid, nic.Guid, StringComparison.OrdinalIgnoreCase))
                    .Where(e => DomainMatcher.IsMatch(value, e.Domain))
                    .Select(e => e.Ip)
                    .Distinct()
                    .ToList();

                if (hits.Count == 0)
                {
                    skipped.Add($"域名「{value}」：还没有解析结果，等待 DNS 刷新");
                    continue;
                }

                foreach (var ip in hits)
                {
                    if (!IPAddress.TryParse(ip, out var addr)) continue;
                    var prefix = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                    AddRoute($"{ip}/{prefix}", ip, prefix, nic, "domain");
                }
                continue;
            }

            var slash = value.IndexOf('/');
            var destIp = value[..slash];
            var prefixLength = int.Parse(value[(slash + 1)..]);
            AddRoute(value, destIp, prefixLength, nic, "static");
        }

        return desired;
    }

    private static bool TryResolveNextHop(
        NicInfo nic, IPAddress dest, List<IpForward.RawRoute> table, out IPAddress nextHop, out string reason)
    {
        // IPv6：不做同网段判断，直接用该网卡的 v6 默认网关
        if (dest.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (nic.HasGatewayV6 && IPAddress.TryParse(nic.GatewayV6, out var gw6))
            {
                nextHop = gw6;
                reason = "";
                return true;
            }

            nextHop = IPAddress.IPv6Any;
            reason = $"网卡「{nic.Name}」没有 IPv6 默认网关";
            return false;
        }

        var onLink = table.Any(r =>
            r.InterfaceIndex == (uint)nic.Index &&
            r.NextHop.ToString() == "0.0.0.0" &&
            r.PrefixLength > 0 &&
            IpForward.IsOnLink(dest, r.Destination, r.PrefixLength));

        if (onLink)
        {
            nextHop = IPAddress.Any;
            reason = "";
            return true;
        }

        if (nic.HasGateway && IPAddress.TryParse(nic.Gateway, out var gw))
        {
            nextHop = gw;
            reason = "";
            return true;
        }

        nextHop = IPAddress.Any;
        reason = $"网卡「{nic.Name}」既无默认网关，也不与目标同网段";
        return false;
    }

    /// <summary>撤销本工具添加的全部路由。</summary>
    public List<string> Cleanup()
    {
        lock (_lock)
        {
            var removed = new List<string>();
            foreach (var r in LoadManaged())
            {
                try
                {
                    if (IpForward.TryDelete(IPAddress.Parse(r.Destination), r.PrefixLength, r.IfIndex))
                        removed.Add($"{r.Cidr} (if {r.IfIndex})");
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "撤销 {Cidr} 失败", r.Cidr);
                }
            }
            SaveManaged(new List<ManagedRoute>());
            return removed;
        }
    }

    /// <summary>诊断用：每条规则当前是否真的生效。</summary>
    public List<object> Diagnose()
    {
        var nics = _nics.GetNics();
        var managed = LoadManaged();
        var result = new List<object>();

        foreach (var rule in _store.All())
        {
            var (value, err) = rule.Normalize();
            var nic = nics.FirstOrDefault(n => string.Equals(n.Guid, rule.NicGuid, StringComparison.OrdinalIgnoreCase));

            var item = new Dictionary<string, object?>
            {
                ["ruleId"] = rule.Id,
                ["type"] = rule.Type,
                ["value"] = rule.Value,
                ["enabled"] = rule.Enabled,
                ["nicName"] = nic?.Name ?? rule.NicName,
                ["nicExists"] = nic is not null,
                ["error"] = err
            };

            if (err is null && nic is not null)
            {
                if (rule.Type == "domain")
                {
                    var ips = _cache.Live()
                        .Where(e => string.Equals(e.NicGuid, nic.Guid, StringComparison.OrdinalIgnoreCase))
                        .Where(e => DomainMatcher.IsMatch(value, e.Domain))
                        .Select(e => e.Ip).Distinct().ToList();

                    var applied = managed.Count(m => ips.Contains(m.Destination) && m.IfIndex == (uint)nic.Index);
                    item["ips"] = ips;
                    item["applied"] = applied > 0;
                    item["appliedCount"] = applied;
                }
                else
                {
                    var slash = value.IndexOf('/');
                    var cidr = value;
                    var applied = managed.Any(m => m.Cidr == cidr && m.IfIndex == (uint)nic.Index);
                    item["applied"] = applied;
                    item["nextHop"] = managed.FirstOrDefault(m => m.Cidr == cidr)?.NextHop;
                }
                item["ifIndex"] = nic.Index;
            }

            result.Add(item);
        }
        return result;
    }
}
