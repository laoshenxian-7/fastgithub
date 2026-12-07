using System.Diagnostics;
using System.IO;

namespace FastGitHub.Shell;

/// <summary>
/// 用显式代理参数启动浏览器，绕开「系统代理配置被浏览器拾取」这一不可靠环节。
/// 显式参数的浏览器会话按 PAC 分流：GitHub 走本程序，其余直连；关掉窗口不影响系统设置。
/// </summary>
public static class BrowserLauncher
{
    private static readonly string[] BrowserCandidates =
    [
        @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
    ];

    /// <summary>用显式代理打开 url；找到浏览器返回 true。</summary>
    public static bool TryLaunch(string url, string proxyServer)
    {
        string? exe = BrowserCandidates.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            return false;
        }

        _ = Process.Start(new ProcessStartInfo(exe)
        {
            Arguments = $"--proxy-server=\"{proxyServer}\" \"{url}\"",
            UseShellExecute = true,
        });

        return true;
    }
}
