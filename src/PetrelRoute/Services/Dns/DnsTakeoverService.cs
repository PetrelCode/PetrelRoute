using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using PetrelRoute.Models;

namespace PetrelRoute.Services.Dns;

/// <summary>
/// 接管系统 DNS：把所有有默认网关的网卡的 IPv4 DNS 指向 127.0.0.1，
/// 让未预解析的域名也走本地代理。原始配置备份到磁盘，可一键还原。
/// 只动 IPv4 —— IPv6 DNS 保持不变，避免代理没监听 v6 时把解析搞坏。
/// </summary>
public sealed class DnsTakeoverService
{
    private sealed record BackupEntry(string Alias, string Mode, string[] Servers);
    private sealed record BackupFile(bool Active, List<BackupEntry> Entries);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly DnsProxyService _proxy;
    private readonly NetworkInfoService _nics;
    private readonly ILogger<DnsTakeoverService> _log;
    private readonly object _lock = new();

    private BackupFile? _backup;

    public DnsTakeoverService(DnsProxyService proxy, NetworkInfoService nics, ILogger<DnsTakeoverService> log)
    {
        _proxy = proxy;
        _nics = nics;
        _log = log;
        _backup = LoadBackup();
    }

    public bool IsActive => _backup?.Active == true;

    public object Snapshot()
    {
        var entries = new List<object>();
        if (_backup is not null)
        {
            foreach (var e in _backup.Entries)
                entries.Add(new { e.Alias, e.Mode, e.Servers });
        }

        return new { active = IsActive, entries };
    }

    // ------------------------------------------------------------ 路径

    private static string BackupPath => Path.Combine(AppPaths.DataDir, "dns-backup.json");

    private BackupFile? LoadBackup()
    {
        try
        {
            if (!File.Exists(BackupPath)) return null;
            return JsonSerializer.Deserialize<BackupFile>(File.ReadAllText(BackupPath), JsonOptions);
        }
        catch { return null; }
    }

    private void SaveBackup(BackupFile? backup)
    {
        lock (_lock)
        {
            _backup = backup;
            try
            {
                if (backup is null)
                {
                    if (File.Exists(BackupPath)) File.Delete(BackupPath);
                }
                else
                {
                    AppPaths.Ensure();
                    File.WriteAllText(BackupPath, JsonSerializer.Serialize(backup, JsonOptions));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "写入 DNS 备份失败");
            }
        }
    }

    // ------------------------------------------------------------ 启用 / 还原

    public (bool Ok, string Message) Enable()
    {
        if (IsActive) return (false, "已经是接管状态");
        if (!_proxy.Running) return (false, "本地 DNS 代理没有在运行，接管会导致全网解析失败");

        var targets = CollectTargets();
        if (targets.Count == 0) return (false, "没有找到可接管的网卡");

        // 先记账再动手
        var entries = targets
            .Select(t => new BackupEntry(t.Nic.Name, t.Mode, t.Servers))
            .ToList();

        SaveBackup(new BackupFile(true, entries));

        var applied = new List<string>();
        foreach (var t in targets)
        {
            var (code, output) = Netsh("interface", "ipv4", "set", "dnsservers",
                $"name={t.Nic.Name}", "static", "127.0.0.1", "primary");

            if (code != 0)
            {
                // 回滚已经改过的
                foreach (var alias in applied)
                {
                    var e = entries.FirstOrDefault(x => x.Alias == alias);
                    if (e is not null) RestoreEntry(e);
                }
                SaveBackup(null);
                return (false, $"设置 {t.Nic.Name} 的 DNS 失败：{output.Trim()}");
            }

            applied.Add(t.Nic.Name);
        }

        _log.LogInformation("已接管 {N} 块网卡的 DNS：{List}", applied.Count, string.Join(", ", applied));
        return (true, $"已接管 {applied.Count} 块网卡的 DNS（{string.Join("、", applied)}）");
    }

    public (bool Ok, string Message) Disable()
    {
        var backup = _backup;
        if (backup is null || backup.Entries.Count == 0) return (false, "没有可还原的记录");

        var failed = new List<string>();
        foreach (var e in backup.Entries)
        {
            if (!RestoreEntry(e)) failed.Add(e.Alias);
        }

        SaveBackup(null);

        if (failed.Count > 0)
            return (false, $"部分网卡还原失败：{string.Join("、", failed)}，请手动检查网络设置");

        _log.LogInformation("已还原 {N} 块网卡的 DNS", backup.Entries.Count);
        return (true, $"已还原 {backup.Entries.Count} 块网卡的 DNS");
    }

    /// <summary>服务启动后调用：接管状态还在就重新下发，代理没起来就先还原。</summary>
    public void ReconcileOnStartup()
    {
        var backup = _backup;
        if (backup is null || !backup.Active) return;

        if (!_proxy.Running)
        {
            _log.LogWarning("DNS 代理未运行，回滚上次的 DNS 接管，避免全网解析失败");
            Disable();
            return;
        }

        foreach (var e in backup.Entries)
        {
            Netsh("interface", "ipv4", "set", "dnsservers",
                $"name={e.Alias}", "static", "127.0.0.1", "primary");
        }

        _log.LogInformation("恢复 DNS 接管：{N} 块网卡", backup.Entries.Count);
    }

    // ------------------------------------------------------------ 细节

    private sealed record Target(NicInfo Nic, string Mode, string[] Servers);

    private List<Target> CollectTargets()
    {
        var result = new List<Target>();
        foreach (var nic in _nics.GetNics())
        {
            if (nic.Status != "Up") continue;
            if (!nic.HasGateway) continue;
            if (nic.Index <= 0) continue;

            var (mode, servers) = ReadCurrentConfig(nic.Guid);
            result.Add(new Target(nic, mode, servers));
        }
        return result;
    }

    /// <summary>读注册表判断是静态还是 DHCP 下发，并取出原始服务器列表。</summary>
    private static (string Mode, string[] Servers) ReadCurrentConfig(string nicId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{nicId}");

            var staticDns = key?.GetValue("NameServer") as string;
            if (!string.IsNullOrWhiteSpace(staticDns))
            {
                var list = SplitServers(staticDns);
                if (list.Length > 0) return ("static", list);
            }

            var dhcpDns = key?.GetValue("DhcpNameServer") as string;
            if (!string.IsNullOrWhiteSpace(dhcpDns))
            {
                var list = SplitServers(dhcpDns);
                if (list.Length > 0) return ("dhcp", list);
            }

            return ("dhcp", Array.Empty<string>());
        }
        catch
        {
            return ("dhcp", Array.Empty<string>());
        }
    }

    private static string[] SplitServers(string raw)
        => raw.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
              .Select(s => s.Trim())
              .Where(s => s.Length > 0)
              .ToArray();

    private bool RestoreEntry(BackupEntry e)
    {
        if (e.Mode == "static" && e.Servers.Length > 0)
        {
            var (code, _) = Netsh("interface", "ipv4", "set", "dnsservers",
                $"name={e.Alias}", "static", string.Join(" ", e.Servers));
            return code == 0;
        }

        var (dhcpCode, _) = Netsh("interface", "ipv4", "set", "dnsservers",
            $"name={e.Alias}", "dhcp");
        return dhcpCode == 0;
    }

    private static (int Code, string Output) Netsh(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.HasExited ? p.ExitCode : -1, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
