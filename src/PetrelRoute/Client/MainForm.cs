using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PetrelRoute.Client;

internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new();
    private readonly NotifyIcon _tray;
    private bool _started;

    /// <summary>由托盘"退出"置位，避免关闭窗口时被拦回托盘。</summary>
    public bool AllowClose { get; set; }

    public MainForm(NotifyIcon tray)
    {
        _tray = tray;

        Text = "PetrelRoute 控制台";
        Icon = IconFactory.AppIcon;
        BackColor = Color.FromArgb(10, 14, 20);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(880, 560);

        // 不能比屏幕还高，否则侧栏底部（主题开关、状态读数）会被截在屏幕外
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        Size = new Size(
            Math.Max(880, Math.Min(1060, area.Width - 60)),
            Math.Max(560, Math.Min(780, area.Height - 40)));

        ShowInTaskbar = true;

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(10, 14, 20);
        Controls.Add(_web);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_started) return;
        _started = true;

        ClientLog.Write("窗口已显示，开始加载");
        try
        {
            await LoadUiAsync();
        }
        catch (Exception ex)
        {
            ClientLog.Write("初始化异常: " + ex);
            FallbackToBrowser("初始化异常：" + ex.Message);
        }
    }

    private async Task LoadUiAsync()
    {
        if (!await ServiceProbe.IsAliveAsync())
        {
            var answer = MessageBox.Show(this,
                $"PetrelRoute 服务没有响应（{ServiceProbe.BaseUrl}）。\n\n是否尝试启动服务？会弹出管理员权限确认。",
                "PetrelRoute", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (answer == DialogResult.Yes)
            {
                ServiceProbe.TryStartServiceElevated();
                for (var i = 0; i < 6 && !await ServiceProbe.IsAliveAsync(); i++)
                    await Task.Delay(1000);
            }

            if (!await ServiceProbe.IsAliveAsync())
            {
                _tray.ShowBalloonTip(4000, "PetrelRoute",
                    "服务未运行。请以管理员身份执行：Start-Service PetrelRoute", ToolTipIcon.Error);
                Hide();
                return;
            }
        }

        // WebView2 运行时检测：缺失则降级到默认浏览器
        string? version = null;
        try
        {
            version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            ClientLog.Write("WebView2 运行时版本: " + (version ?? "(null)"));
        }
        catch (Exception ex)
        {
            ClientLog.Write("WebView2 运行时不可用: " + ex.GetType().Name + " " + ex.Message);
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            FallbackToBrowser("未检测到 WebView2 运行时");
            return;
        }

        try
        {
            // WebView2 默认把缓存写到 exe 同级目录，装到 Program Files 会因无写权限失败，
            // 也会把安装目录撑大十几 MB。必须显式指定到 LocalAppData。
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PetrelRoute", "WebView2");
            Directory.CreateDirectory(userDataFolder);

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            ClientLog.Write("创建 WebView2 环境，数据目录: " + userDataFolder);
            await _web.EnsureCoreWebView2Async(environment);
            ClientLog.Write("WebView2 就绪");

            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            // 带一次性版本号，确保不会命中上一次留下的 HTML 缓存
            _web.Source = new Uri($"{ServiceProbe.BaseUrl}?v={DateTime.UtcNow.Ticks}");
        }
        catch (Exception ex)
        {
            FallbackToBrowser("WebView2 初始化失败：" + ex.Message);
        }
    }

    private void FallbackToBrowser(string reason)
    {
        _tray.ShowBalloonTip(5000, "PetrelRoute",
            reason + "，已改用默认浏览器打开控制台。", ToolTipIcon.Info);
        ServiceProbe.OpenBrowser();
        Hide();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(1500, "PetrelRoute", "已最小化到托盘，右键图标可退出。", ToolTipIcon.None);
            return;
        }

        base.OnFormClosing(e);
    }
}
