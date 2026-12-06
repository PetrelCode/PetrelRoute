using System.Collections.Concurrent;
using System.Text.Json;

namespace PetrelRoute.Services.Dns;

/// <summary>域名 → IP 的解析结果缓存，带 TTL。路由从这里取"当前应该走哪几个 IP"。</summary>
public sealed class DomainCache
{
    public sealed record Entry(string Domain, string Ip, string NicGuid, DateTime ExpiresAt, int Ttl);

    private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public event Action? Changed;

    public DomainCache() => Load();

    // ------------------------------------------------------------ 持久化

    /// <summary>启动时读回未过期的解析结果，省掉重启后第一次解析的等待。</summary>
    public void Load()
    {
        try
        {
            var path = AppPaths.DomainCacheFile;
            if (!File.Exists(path)) return;

            var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), JsonOptions);
            if (list is null) return;

            var now = DateTime.UtcNow;
            foreach (var e in list)
            {
                if (e is null || string.IsNullOrEmpty(e.Domain) || string.IsNullOrEmpty(e.Ip)) continue;
                if (e.ExpiresAt <= now) continue;
                _map[Key(e.Domain, e.Ip, e.NicGuid)] = e;
            }
        }
        catch { /* 缓存损坏不影响主流程 */ }
    }

    public void Save()
    {
        try
        {
            AppPaths.Ensure();
            var live = Live();
            var tmp = AppPaths.DomainCacheFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(live, JsonOptions));
            File.Move(tmp, AppPaths.DomainCacheFile, overwrite: true);
        }
        catch { }
    }

    private static string Key(string domain, string ip, string nicGuid)
        => $"{domain.ToLowerInvariant()}|{ip}|{nicGuid}";

    public void Record(string domain, string nicGuid, IEnumerable<string> ips, int ttl)
    {
        var effective = ttl <= 0 ? 60 : Math.Clamp(ttl, 30, 3600);
        var expires = DateTime.UtcNow.AddSeconds(effective);
        var changed = false;

        foreach (var ip in ips)
        {
            var key = Key(domain, ip, nicGuid);
            if (_map.TryGetValue(key, out var old) &&
                old.ExpiresAt > expires &&
                old.ExpiresAt > DateTime.UtcNow)
            {
                continue;
            }

            _map[key] = new Entry(domain.ToLowerInvariant(), ip, nicGuid, expires, effective);
            changed = true;
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>当前仍有效（未过期）的解析结果。</summary>
    public IReadOnlyList<Entry> Live()
        => _map.Values.Where(e => e.ExpiresAt > DateTime.UtcNow).ToList();

    /// <summary>清理过期项，返回清理数量。</summary>
    public int Sweep()
    {
        var now = DateTime.UtcNow;
        var removed = 0;
        foreach (var kv in _map)
        {
            if (kv.Value.ExpiresAt <= now && _map.TryRemove(kv.Key, out _)) removed++;
        }
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        _map.Clear();
        Changed?.Invoke();
    }

    public List<object> Snapshot()
        => _map.Values
            .OrderBy(e => e.Domain).ThenBy(e => e.Ip)
            .Select(e => (object)new
            {
                domain = e.Domain,
                ip = e.Ip,
                nicGuid = e.NicGuid,
                ttl = e.Ttl,
                remainSeconds = Math.Max(0, (int)(e.ExpiresAt - DateTime.UtcNow).TotalSeconds)
            })
            .ToList();
}
