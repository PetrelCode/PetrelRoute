using System.Diagnostics;

namespace PetrelRoute.Client;

/// <summary>与服务端的唯一通道：HTTP。服务跑在 SYSTEM 会话，客户端只管显示和发指令。</summary>
internal static class ServiceProbe
{
    public const string BaseUrl = "http://127.0.0.1:5175";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    public static async Task<bool> IsAliveAsync()
    {
        try
        {
            using var res = await Http.GetAsync(BaseUrl + "/api/status");
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> PostAsync(string path)
    {
        try
        {
            using var res = await Http.PostAsync(BaseUrl + path, null);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static void OpenBrowser()
    {
        try
        {
            Process.Start(new ProcessStartInfo(BaseUrl) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>尝试以管理员身份拉起服务（会触发 UAC）。</summary>
    public static void TryStartServiceElevated()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = "-NoProfile -WindowStyle Hidden -Command \"Start-Service PetrelRoute\""
            };
            Process.Start(psi);
        }
        catch { }
    }
}
