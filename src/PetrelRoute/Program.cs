using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using PetrelRoute.Client;
using PetrelRoute.Interop;
using PetrelRoute.Models;
using PetrelRoute.Services;
using PetrelRoute.Services.Dns;

namespace PetrelRoute;

/// <summary>
/// 单 exe 三模式：
///   SCM 启动    → 服务模式（无界面，跑 Web 主机）
///   带子命令    → CLI 模式（install / uninstall / status / cleanup / selftest / server）
///   用户双击    → 客户端模式（托盘 + WebView2 窗口）
/// </summary>
internal static class Program
{
    private const string Url = "http://127.0.0.1:5175";
    private const string ServiceMutexName = @"Global\PetrelRoute.Service";
    private const string ClientMutexName = @"Local\PetrelRoute.Client.Instance";
    private const string ClientShowEventName = @"Local\PetrelRoute.Client.Show";

    [STAThread]
    private static void Main(string[] args)
    {
        // 1) 被 SCM 拉起
        if (WindowsServiceHelpers.IsWindowsService())
        {
            RunService();
            return;
        }

        var command = args.Length > 0 ? args[0].TrimStart('-', '/').ToLowerInvariant() : "";

        // 2) 命令行
        switch (command)
        {
            case "selftest":
                AttachConsole();
                SelfTest();
                return;

            case "install":
                AttachConsole();
                InstallService();
                return;

            case "uninstall":
                AttachConsole();
                UninstallService();
                return;

            case "status":
                AttachConsole();
                ShowStatus();
                return;

            case "cleanup":
                AttachConsole();
                CleanupOrphanRoutes();
                return;

            case "server":
                AttachConsole();
                RunService();
                return;
        }

        // 3) 默认：桌面客户端
        RunClient(args);
    }

    // ================================================================ 服务模式

    private static void RunService()
    {
        using var mutex = new Mutex(true, ServiceMutexName, out var createdNew);
        if (!createdNew)
        {
            Log("服务实例已在运行，退出");
            return;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Host.UseWindowsService(o => o.ServiceName = ServiceInstaller.ServiceName);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Logging.AddProvider(new FileLoggerProvider());

        builder.Services.Configure<DnsProxyOptions>(builder.Configuration.GetSection("DnsProxy"));
        builder.Services.AddSingleton<NetworkInfoService>();
        builder.Services.AddSingleton<RuleStore>();
        builder.Services.AddSingleton<DomainCache>();
        builder.Services.AddSingleton<RouteEngine>();
        builder.Services.AddSingleton<DomainResolver>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DomainResolver>());
        builder.Services.AddSingleton<DnsProxyService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DnsProxyService>());
        builder.Services.AddSingleton<DnsTakeoverService>();

        var app = builder.Build();

        // 本地服务，缓存毫无收益，却会让 WebView2 拿着旧页面不放
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                ctx.Context.Response.Headers["Pragma"] = "no-cache";
                ctx.Context.Response.Headers["Expires"] = "0";
            }
        });

        // 首页每次现读现注入版本戳，避免服务没重启就吃到旧页面
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers["Pragma"] = "no-cache";
            return Results.Content(BuildIndexHtml(), "text/html; charset=utf-8");
        });

        MapApi(app);

        // 优雅停止：撤销本工具加的所有路由，避免留下指向死网关的静默黑洞
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                var log = NewLogger(app.Services);

                // 先还原 DNS，再撤路由 —— 顺序反了会有一小段全网解析失败的窗口
                var takeover = app.Services.GetRequiredService<DnsTakeoverService>();
                if (takeover.IsActive)
                {
                    var (_, msg) = takeover.Disable();
                    log.LogInformation("停止中：{Msg}", msg);
                }

                var engine = app.Services.GetRequiredService<RouteEngine>();
                engine.PrepareShutdown();
                var removed = engine.Cleanup();
                log.LogInformation("停止中：已撤销 {N} 条路由", removed.Count);
            }
            catch (Exception ex)
            {
                try
                {
                    NewLogger(app.Services).LogWarning(ex, "停止清理失败");
                }
                catch { }
            }
        });

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                var resolver = app.Services.GetRequiredService<DomainResolver>();
                var engine = app.Services.GetRequiredService<RouteEngine>();
                var log = NewLogger(app.Services);

                // 代理起来了再校正 DNS 接管状态，否则可能把 DNS 指向一个没监听的端口
                try { app.Services.GetRequiredService<DnsTakeoverService>().ReconcileOnStartup(); }
                catch (Exception ex) { log.LogWarning(ex, "DNS 接管状态校正失败"); }

                try { await resolver.ResolveAllAsync(); }
                catch (Exception ex) { log.LogWarning(ex, "启动预解析失败"); }

                try
                {
                    var report = engine.Sync();
                    log.LogInformation("启动同步：新增 {A}，撤销 {R}，跳过 {S}，错误 {E}",
                        report.Added.Count, report.Removed.Count, report.Skipped.Count, report.Errors.Count);
                    foreach (var e in report.Errors) log.LogWarning("  {E}", e);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "启动同步失败（是否以管理员身份运行？）");
                }
            });
        });

        var isService = WindowsServiceHelpers.IsWindowsService();
        if (!isService)
        {
            Console.WriteLine();
            Console.WriteLine("  PetrelRoute  服务端（前台模式）");
            Console.WriteLine($"  控制台: {Url}");
            if (!IsElevated()) Console.WriteLine("  [警告] 非管理员权限，修改路由会失败");
            Console.WriteLine();
        }

        try
        {
            app.Run(Url);
        }
        catch (Exception ex)
        {
            Log($"启动失败：{ex.Message}（端口 {Url} 可能被占用）");
        }
    }

    private static ILogger NewLogger(IServiceProvider services)
        => services.GetRequiredService<ILoggerFactory>().CreateLogger("PetrelRoute");

    /// <summary>读取 index.html，注入资源版本戳与程序集版本号。</summary>
    private static string BuildIndexHtml()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var file = Path.Combine(dir, "index.html");

        var html = File.Exists(file)
            ? File.ReadAllText(file)
            : "<h1>wwwroot/index.html 缺失</h1>";

        long stamp = 0;
        try
        {
            stamp = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => File.GetLastWriteTimeUtc(f).Ticks)
                .DefaultIfEmpty(0)
                .Max();
        }
        catch { }

        return html
            .Replace("{{stamp}}", stamp.ToString())
            .Replace("{{version}}", AppVersion);
    }

    /// <summary>界面铭牌显示的版本，取自程序集，避免手写漂移。</summary>
    private static readonly string AppVersion = ResolveVersion();

    private static string ResolveVersion()
    {
        try
        {
            var asm = typeof(Program).Assembly;
            var info = asm
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            if (!string.IsNullOrWhiteSpace(info))
            {
                // 去掉 +commit 后缀
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }

            return asm.GetName().Version?.ToString(3) ?? "0.0.0";
        }
        catch { return "0.0.0"; }
    }

    private static void MapApi(WebApplication app)
    {
        app.MapGet("/api/status", (RuleStore store, RouteEngine engine, DnsProxyService proxy, DomainCache cache, IOptions<DnsProxyOptions> opt) =>
        {
            var managed = engine.GetManaged();
            return Results.Ok(new
            {
                elevated = IsElevated(),
                serviceMode = WindowsServiceHelpers.IsWindowsService(),
                serviceName = ServiceInstaller.ServiceName,
                serviceState = ServiceInstaller.QueryState(),
                ruleCount = store.All().Count,
                domainRuleCount = store.All().Count(r => r.Type == "domain"),
                managedCount = managed.Count,
                managed,
                dns = new
                {
                    enabled = opt.Value.Enabled,
                    listen = opt.Value.Listen,
                    port = opt.Value.Port,
                    running = proxy.Running,
                    error = proxy.LastError,
                    queries = proxy.QueryCount,
                    hits = proxy.HitCount,
                    cacheSize = cache.Live().Count
                },
                dataDir = AppPaths.DataDir
            });
        });

        app.MapGet("/api/nics", (NetworkInfoService nics) => Results.Ok(nics.GetNics()));

        app.MapGet("/api/rules", (RuleStore store) => Results.Ok(store.All()));

        app.MapPost("/api/rules", async (Rule input, RuleStore store, RouteEngine engine, DomainResolver resolver) =>
        {
            var (value, error) = input.Normalize();
            if (error is not null) return Results.BadRequest(new { error });

            input.Value = value;
            if (string.IsNullOrEmpty(input.Id)) input.Id = Guid.NewGuid().ToString("N")[..8];
            store.Upsert(input);

            if (input.Type == "domain") await resolver.ResolveAllAsync();

            var report = engine.Sync();
            return Results.Ok(new { rule = input, report });
        });

        app.MapDelete("/api/rules/{id}", (string id, RuleStore store, RouteEngine engine) =>
        {
            if (!store.Remove(id)) return Results.NotFound(new { error = "规则不存在" });
            return Results.Ok(new { report = engine.Sync() });
        });

        app.MapPost("/api/rules/{id}/toggle", async (string id, RuleStore store, RouteEngine engine, DomainResolver resolver) =>
        {
            var rule = store.Find(id);
            if (rule is null) return Results.NotFound(new { error = "规则不存在" });
            rule.Enabled = !rule.Enabled;
            store.Upsert(rule);

            if (rule.Enabled && rule.Type == "domain") await resolver.ResolveAllAsync();

            return Results.Ok(new { rule, report = engine.Sync() });
        });

        app.MapPost("/api/apply", (RouteEngine engine) => Results.Ok(new { report = engine.Sync() }));

        app.MapPost("/api/cleanup", (RouteEngine engine) =>
            Results.Ok(new { removed = engine.Cleanup() }));

        app.MapGet("/api/dns/status", (DnsProxyService proxy, DomainCache cache, IOptions<DnsProxyOptions> opt) => Results.Ok(new
        {
            enabled = opt.Value.Enabled,
            listen = opt.Value.Listen,
            port = opt.Value.Port,
            running = proxy.Running,
            error = proxy.LastError,
            queries = proxy.QueryCount,
            hits = proxy.HitCount,
            cacheSize = cache.Live().Count
        }));

        app.MapGet("/api/dns/cache", (DomainCache cache) => Results.Ok(cache.Snapshot()));

        app.MapGet("/api/dns/takeover", (DnsTakeoverService takeover) => Results.Ok(takeover.Snapshot()));

        app.MapPost("/api/dns/takeover/enable", (DnsTakeoverService takeover) =>
        {
            var (ok, message) = takeover.Enable();
            return ok
                ? Results.Ok(new { ok, message })
                : Results.BadRequest(new { error = message });
        });

        app.MapPost("/api/dns/takeover/disable", (DnsTakeoverService takeover) =>
        {
            var (ok, message) = takeover.Disable();
            return ok
                ? Results.Ok(new { ok, message })
                : Results.BadRequest(new { error = message });
        });

        app.MapPost("/api/dns/resolve", async (DomainResolver resolver, RouteEngine engine) =>
        {
            await resolver.ResolveAllAsync();
            return Results.Ok(new { report = engine.Sync(), cache = "ok" });
        });

        app.MapPost("/api/dns/clear", (DomainCache cache, RouteEngine engine) =>
        {
            cache.Clear();
            return Results.Ok(new { report = engine.Sync() });
        });

        app.MapGet("/api/diagnose", (RouteEngine engine, NetworkInfoService nics, DomainCache cache) =>
        {
            // 只回本工具真正写入的路由，别把系统默认路由混进来
            var owned = engine.GetManaged()
                .Select(m => $"{m.Cidr}|{m.IfIndex}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return Results.Ok(new
            {
                rules = engine.Diagnose(),
                cache = cache.Snapshot(),
                routes = IpForward.ReadAllRoutes()
                    .Where(r => owned.Contains($"{r.Cidr}|{r.InterfaceIndex}"))
                    .Select(r => new { cidr = r.Cidr, nextHop = r.NextHop.ToString(), ifIndex = r.InterfaceIndex, metric = r.Metric })
                    .OrderBy(r => r.cidr)
                    .ToList(),
                defaultRoutes = nics.GetNics()
                    .Where(n => n.HasGateway)
                    .Select(n => new { n.Name, n.Index, n.Gateway, n.EffectiveMetric, n.PrimaryIPv4 })
                    .ToList()
            });
        });
    }

    // ================================================================ 客户端模式

    private static void RunClient(string[] args)
    {
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ClientShowEventName);
        using var mutex = new Mutex(true, ClientMutexName, out var createdNew);

        if (!createdNew)
        {
            try { showSignal.Set(); } catch { }
            return;
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }
        catch { }

        // --autostart 由开机自启写入注册表时带上，此时只待在托盘不弹窗
        var showOnStart = !args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        Application.Run(new TrayContext(showSignal, showOnStart));
    }

    // ================================================================ 辅助

    private const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    /// <summary>WinExe 没有控制台，CLI 模式临时挂到父进程控制台才能看到输出。</summary>
    private static void AttachConsole()
    {
        try
        {
            if (AttachConsole(AttachParentProcess))
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
                Console.SetOut(stdout);
            }
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch { /* 无控制台或编码不支持，忽略 */ }
    }

    private static void Log(string message)
    {
        try { Console.WriteLine(message); } catch { }
        ClientLog.Write(message);
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static void SelfTest()
    {
        Console.WriteLine("=== PetrelRoute 自检 ===");
        Console.WriteLine($"MIB_IPFORWARD_ROW2 大小 = {IpForward.RowSize}  (期望 104)");

        try
        {
            var routes = IpForward.ReadRoutes();
            Console.WriteLine($"路由表 IPv4 条目数 = {routes.Count}");
            foreach (var r in routes.OrderBy(r => r.PrefixLength).Take(10))
                Console.WriteLine($"  {r}");

            foreach (var idx in routes.Where(r => r.PrefixLength == 0).Select(r => r.InterfaceIndex).Distinct())
                Console.WriteLine($"  接口 {idx} metric = {IpForward.GetInterfaceMetric(idx)}");

            // IPv6 双栈自检
            var v6 = IpForward.ReadRoutes(IpForward.AF_INET6);
            Console.WriteLine($"IPv6 路由条目数 = {v6.Count}");

            var def6 = v6.FirstOrDefault(r => r.PrefixLength == 0);
            if (def6 is null)
            {
                Console.WriteLine("IPv6 写入测试：跳过（本机无 IPv6 默认路由）");
            }
            else
            {
                var probe = IPAddress.Parse("fd3f:9a1c:7b2e::1");
                try
                {
                    IpForward.TryAdd(probe, 128, def6.NextHop, def6.InterfaceIndex, 1);
                    var written = IpForward.ReadRoutes(IpForward.AF_INET6)
                        .Any(r => r.PrefixLength == 128 && r.Destination.Equals(probe));
                    Console.WriteLine($"IPv6 写入测试：{(written ? "成功" : "失败")}");
                    IpForward.TryDelete(probe, 128, def6.InterfaceIndex);
                    Console.WriteLine("IPv6 清理完成");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("IPv6 写入异常: " + ex.Message);
                }
            }

            Console.WriteLine("=== 读取正常 ===");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"读取失败: {ex.Message}");
        }
    }

    private static void InstallService()
    {
        var exe = Environment.ProcessPath ?? "";
        Console.WriteLine($"可执行文件：{exe}");

        if (!IsElevated())
        {
            Console.WriteLine("[失败] 安装服务需要管理员权限，请以管理员身份运行");
            return;
        }

        if (!File.Exists(exe))
        {
            Console.WriteLine("[失败] 找不到可执行文件");
            return;
        }

        Console.WriteLine("正在安装服务…");
        var (ok, message) = ServiceInstaller.Install(exe);
        Console.WriteLine((ok ? "[成功] " : "[失败] ") + message);

        if (ok)
        {
            Thread.Sleep(1500);
            Console.WriteLine($"当前状态：{ServiceInstaller.QueryState()}");
            Console.WriteLine($"控制台：{Url}");
        }
    }

    private static void UninstallService()
    {
        if (!IsElevated())
        {
            Console.WriteLine("[失败] 卸载服务需要管理员权限，请以管理员身份运行");
            return;
        }

        Console.WriteLine("正在停止并删除服务…");
        var (ok, message) = ServiceInstaller.Uninstall();
        Console.WriteLine((ok ? "[成功] " : "[失败] ") + message);

        CleanupOrphanRoutes();
    }

    private static void ShowStatus()
    {
        var installed = ServiceInstaller.IsInstalled();
        Console.WriteLine($"服务名   : {ServiceInstaller.ServiceName}");
        Console.WriteLine($"已安装   : {(installed ? "是" : "否")}");
        if (installed)
            Console.WriteLine($"运行状态 : {ServiceInstaller.QueryState()}");
        Console.WriteLine($"控制台   : {Url}");
        Console.WriteLine($"数据目录 : {AppPaths.DataDir}");
    }

    private static void CleanupOrphanRoutes()
    {
        try
        {
            if (!File.Exists(AppPaths.StateFile))
            {
                Console.WriteLine("没有待清理的路由记录");
                return;
            }

            var list = JsonSerializer.Deserialize<List<ManagedRoute>>(File.ReadAllText(AppPaths.StateFile))
                       ?? new List<ManagedRoute>();

            if (list.Count == 0)
            {
                Console.WriteLine("没有待清理的路由记录");
                return;
            }

            var removed = 0;
            foreach (var r in list)
            {
                try
                {
                    if (IPAddress.TryParse(r.Destination, out var dest) &&
                        IpForward.TryDelete(dest, r.PrefixLength, r.IfIndex))
                    {
                        removed++;
                        Console.WriteLine($"  已撤销 {r.Cidr} (if {r.IfIndex})");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  撤销 {r.Cidr} 失败：{ex.Message}");
                }
            }

            File.WriteAllText(AppPaths.StateFile, "[]");
            Console.WriteLine($"共清理 {removed} 条路由");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"清理失败：{ex.Message}");
        }
    }
}
