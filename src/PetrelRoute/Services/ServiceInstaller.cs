using System.Diagnostics;
using System.Text;

namespace PetrelRoute.Services;

/// <summary>用 sc.exe 完成 Windows 服务的安装 / 卸载 / 状态查询（不引入额外包）。</summary>
public static class ServiceInstaller
{
    public const string ServiceName = "PetrelRoute";
    public const string DisplayName = "PetrelRoute 网卡路由";
    private const string Description = "按 IP / 网段 / 域名把流量固定到指定网卡的路由调度服务";

    private static (int Code, string Output) Sc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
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

    public static bool IsInstalled() => Sc("query", ServiceName).Code == 0;

    public static bool IsRunning()
    {
        var (code, output) = Sc("query", ServiceName);
        return code == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    public static string QueryState()
    {
        var (code, output) = Sc("query", ServiceName);
        if (code != 0) return "未安装";
        if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "运行中";
        if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "已停止";
        if (output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) return "启动中";
        if (output.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return "停止中";
        return "未知";
    }

    public static (bool Ok, string Message) Install(string exePath)
    {
        var notes = new List<string>();

        // 幂等：升级或换安装目录时，旧服务会指向老路径，必须先清掉再建
        if (IsInstalled())
        {
            var (okOld, msgOld) = Uninstall();
            if (!okOld)
                return (false, "清理旧服务失败：" + msgOld);
            notes.Add("已移除旧服务");
        }

        var quoted = $"\"{exePath}\"";
        var create = Sc("create", ServiceName,
            "binPath=", quoted,
            "start=", "delayed-auto",
            "DisplayName=", DisplayName);
        if (create.Code != 0)
            return (false, $"创建服务失败（退出码 {create.Code}）：{create.Output.Trim()}");

        Sc("description", ServiceName, Description);

        // 失败后自动重启：5s / 10s / 60s，一天后重置计数
        Sc("failure", ServiceName, "reset=", "86400",
            "actions=", "restart/5000/restart/10000/restart/60000");

        var start = Sc("start", ServiceName);
        if (start.Code != 0)
        {
            notes.Add($"服务已创建，但启动失败（退出码 {start.Code}）：{start.Output.Trim()}");
            return (true, string.Join("；", notes));
        }

        notes.Add("服务已安装并启动，已设置为开机自启（延迟启动）");
        return (true, string.Join("；", notes));
    }

    public static (bool Ok, string Message) Uninstall()
    {
        if (!IsInstalled()) return (false, "服务未安装");

        if (IsRunning())
        {
            Sc("stop", ServiceName);
            for (var i = 0; i < 20 && IsRunning(); i++) Thread.Sleep(500);
        }

        var del = Sc("delete", ServiceName);
        if (del.Code != 0)
            return (false, $"删除服务失败（退出码 {del.Code}）：{del.Output.Trim()}");

        return (true, "服务已停止并删除");
    }
}
