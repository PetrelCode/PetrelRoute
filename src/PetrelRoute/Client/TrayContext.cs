using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using PetrelRoute.Services;
using WinTimer = System.Windows.Forms.Timer;

namespace PetrelRoute.Client;

internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly EventWaitHandle _showSignal;
    private readonly WinTimer _signalTimer;
    private MainForm? _form;

    public TrayContext(EventWaitHandle showSignal, bool showOnStart)
    {
        _showSignal = showSignal;

        var menu = new ContextMenuStrip { ShowImageMargin = false };

        var open = new ToolStripMenuItem("打开控制台") { Font = new Font(menu.Font, FontStyle.Bold) };
        open.Click += (_, _) => ShowWindow();
        menu.Items.Add(open);

        menu.Items.Add(new ToolStripSeparator());

        var apply = new ToolStripMenuItem("立即应用规则");
        apply.Click += async (_, _) =>
        {
            var ok = await ServiceProbe.PostAsync("/api/apply");
            Balloon(ok ? "规则已同步到路由表" : "同步失败：服务未响应",
                ok ? ToolTipIcon.Info : ToolTipIcon.Error);
        };
        menu.Items.Add(apply);

        var cleanup = new ToolStripMenuItem("撤销全部路由");
        cleanup.Click += async (_, _) =>
        {
            var ok = await ServiceProbe.PostAsync("/api/cleanup");
            Balloon(ok ? "已撤销本工具添加的所有路由" : "撤销失败：服务未响应",
                ok ? ToolTipIcon.Info : ToolTipIcon.Error);
        };
        menu.Items.Add(cleanup);

        menu.Items.Add(new ToolStripSeparator());

        _autoStartItem = new ToolStripMenuItem("开机自动启动")
        {
            CheckOnClick = true,
            Checked = AutoStart.IsEnabled
        };
        _autoStartItem.Click += (_, _) => AutoStart.Set(_autoStartItem.Checked);
        menu.Items.Add(_autoStartItem);

        menu.Items.Add(new ToolStripSeparator());

        var stopAndExit = new ToolStripMenuItem("停止服务并退出")
        {
            ForeColor = Color.FromArgb(248, 113, 113)
        };
        stopAndExit.Click += async (_, _) => await StopServiceAndExitAsync();
        menu.Items.Add(stopAndExit);

        var exit = new ToolStripMenuItem("退出");
        exit.Click += (_, _) => ExitApp();
        menu.Items.Add(exit);

        // 服务没在跑时置灰，避免点了没反应
        menu.Opening += (_, _) =>
            stopAndExit.Enabled = ServiceInstaller.IsInstalled() && ServiceInstaller.IsRunning();

        _tray = new NotifyIcon
        {
            Icon = IconFactory.AppIcon,
            Text = "PetrelRoute · 网卡路由",
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => ShowWindow();

        // 用 UI 线程定时器消费"再次双击 exe"的信号，避免跨线程操作控件
        _signalTimer = new WinTimer { Interval = 400 };
        _signalTimer.Tick += (_, _) =>
        {
            if (!_showSignal.WaitOne(0)) return;
            ShowWindow();
        };
        _signalTimer.Start();

        // 手动双击启动 → 直接开窗；开机自启 → 静默待在托盘
        if (showOnStart) _showSignal.Set();
    }

    private void ShowWindow()
    {
        if (_form is null || _form.IsDisposed)
        {
            _form = new MainForm(_tray);
        }

        if (!_form.Visible) _form.Show();

        if (_form.WindowState == FormWindowState.Minimized)
            _form.WindowState = FormWindowState.Normal;

        _form.Activate();
        _form.BringToFront();
    }

    private void Balloon(string message, ToolTipIcon icon)
        => _tray.ShowBalloonTip(2500, "PetrelRoute", message, icon);

    /// <summary>停服务需要提权：拉起一个 runas 的 PowerShell 执行 Stop-Service，等它真的停下来再退出。</summary>
    private async Task StopServiceAndExitAsync()
    {
        var answer = MessageBox.Show(
            "将停止 PetrelRoute 服务并退出客户端。\n\n" +
            "停止服务会自动撤销本工具添加的所有路由，依赖这些规则的内网访问会立即中断。\n\n" +
            "确定继续吗？",
            "PetrelRoute",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);

        if (answer != DialogResult.OK) return;

        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = "-NoProfile -WindowStyle Hidden -Command \"Stop-Service PetrelRoute -Force\""
            };

            using var process = Process.Start(psi);
            if (process is not null) await process.WaitForExitAsync();
        }
        catch (Win32Exception)
        {
            // 用户在 UAC 弹窗上点了"否"
            MessageBox.Show("已取消：停止服务需要管理员权限。", "PetrelRoute",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        catch (Exception ex)
        {
            MessageBox.Show("停止服务失败：" + ex.Message, "PetrelRoute",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        for (var i = 0; i < 20 && ServiceInstaller.IsRunning(); i++)
            await Task.Delay(500);

        ExitApp();
    }

    private void ExitApp()
    {
        _signalTimer.Stop();

        if (_form is { IsDisposed: false })
        {
            _form.AllowClose = true;
            _form.Close();
            _form.Dispose();
        }

        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }
}
