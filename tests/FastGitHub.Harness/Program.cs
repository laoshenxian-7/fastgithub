using System.Net;
using FastGitHub.Engine;
using FastGitHub.Shell;

internal static class Program
{
    private static int _fails;

    private static void Check(bool cond, string ok, string ko)
    {
        if (cond) { Console.Error.WriteLine("[PASS] " + ok); }
        else { Console.Error.WriteLine("[FAIL] " + ko); _fails++; }
    }

    private static string AutoCfg() => (string?)Microsoft.Win32.Registry
        .CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings")
        ?.GetValue("AutoConfigUrl") ?? "";
    private static string ProxySrv() => (string?)Microsoft.Win32.Registry
        .CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings")
        ?.GetValue("ProxyServer") ?? "";

    private static (string Value, int Code) GitRead(string key)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", $"config --global {key}")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return (output, p.ExitCode);
        }
        catch { return ("", -1); }
    }

    private static void GitSet(string key, string? val)
    {
        string args = val is null ? $"config --global --unset {key}" : $"config --global {key} {val}";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", args)
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
        }
        catch { }
    }

    private static string Git(string key) => GitRead(key).Value;

    private static bool PortIdle()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("netstat", "-ano")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            // 只认 LISTENING 状态：TIME_WAIT 是刚关连接的残留，不是泄漏。
            foreach (string line in output.Split('\n'))
            {
                if ((line.Contains(":18080") || line.Contains(":18081")) && line.Contains("LISTENING"))
                {
                    return false;
                }
            }
            return true;
        }
        catch { return true; }
    }

    private static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "all";
        Console.Error.WriteLine("MODE=" + mode);
        if (mode == "proxy") { return ProxyOnly(); }
        if (mode == "git") { return GitOnly(); }
        if (mode == "reg") { return RegOnly(); }
        if (mode == "doh") { return DohOnly(); }
        if (mode == "serve") { return ServeOnly(); }
        return FullRun();
    }

    private static int ProxyOnly()
    {
        var svc = new AccelerationService();
        try { svc.StartAccelerating(18080); Console.Error.WriteLine("started"); }
        catch (Exception ex) { Console.Error.WriteLine("ex: " + ex); return 1; }
        string pac;
        using (var wc = new WebClient()) { pac = wc.DownloadString("http://127.0.0.1:18080/proxy.pac"); }
        Console.Error.WriteLine("pac-ok=" + pac.Contains("FindProxyForURL"));
        try
        {
            var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/");
            req.Proxy = new WebProxy("http://127.0.0.1:18080");
            req.Timeout = 30000;
            using var resp = (HttpWebResponse)req.GetResponse();
            Console.Error.WriteLine("connect=" + (int)resp.StatusCode);
        }
        catch (Exception ex) { var status = ex is WebException we && we.Response is HttpWebResponse r ? (int)r.StatusCode : -1; Console.Error.WriteLine("connect-ex: " + ex.GetType().Name + " msg=" + ex.Message + " status=" + status); }
        svc.StopAccelerating();
        Console.Error.WriteLine("stopped");
        return 0;
    }

    private static int GitOnly()
    {
        var git = new SystemGitRunner();
        Console.Error.WriteLine("read1='" + GitRead("http.proxy").Value + "'");
        var r = git.Run("config", "--global", "http.proxy", "http://127.0.0.1:18080");
        Console.Error.WriteLine("set-exit=" + r.ExitCode + " out='" + r.Output + "'");
        Console.Error.WriteLine("read2='" + GitRead("http.proxy").Value + "'");
        var u = git.Run("config", "--global", "--unset", "http.proxy");
        Console.Error.WriteLine("unset-exit=" + u.ExitCode);
        return 0;
    }

    private static int RegOnly()
    {
        var store = new RegistryProxyStore();
        var cfg = new ProxyConfigurator(store);
        string before = AutoCfg();
        cfg.Enable(18080);
        Console.Error.WriteLine("after=" + AutoCfg());
        cfg.Restore();
        Console.Error.WriteLine("restored=" + AutoCfg() + " (before=" + before + ")");
        return 0;
    }

    private static int DohOnly()
    {
        using var resolver = new DohResolver(DohHttpClient.CreateClient);
        try
        {
            var ips = resolver.ResolveAsync("api.github.com").GetAwaiter().GetResult();
            Console.Error.WriteLine("ips=" + string.Join(",", ips));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("doh-ex: " + ex.GetType().Name + " " + ex.Message);
            return 1;
        }
    }

    private static int ServeOnly()
    {
        var svc = new AccelerationService();
        svc.StartAccelerating(18080);
        Console.Error.WriteLine("serving on 18080 for 300s");
        Thread.Sleep(300_000);
        svc.StopAccelerating();
        return 0;
    }

    private static int FullRun()
    {
        var svc = new AccelerationService();
        string originalAuto = AutoCfg();
        string originalSrv = ProxySrv();
        string gitOrigHttp = Git("http.proxy");
        string gitOrigHttps = Git("https.proxy");
        string activePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastGitHub", "active.json");
        Console.WriteLine($"[INFO] 原值: AutoConfigUrl='{originalAuto}' ProxyServer='{originalSrv}' gitHttp='{gitOrigHttp}' gitHttps='{gitOrigHttps}'");

        // ---------- 1. 开启 ----------
        Console.Error.WriteLine("STEP1-before-start");
        try
        {
            svc.StartAccelerating(18080);
            Console.Error.WriteLine("STEP2-after-start");
            Check(AutoCfg() == "http://127.0.0.1:18080/proxy.pac", "AutoConfigUrl 写入 PAC", $"AutoConfigUrl='{AutoCfg()}'");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("STEP2-ex: " + ex);
            Check(false, "", "开启抛异常: " + ex.Message);
        }

        Check(ProxySrv() == originalSrv, "ProxyServer 原值未动", $"ProxyServer 被改成 '{ProxySrv()}'");
        Check(Git("http.proxy") == "http://127.0.0.1:18080" && Git("https.proxy") == "http://127.0.0.1:18080",
            "git 接管", $"git http='{Git("http.proxy")}' https='{Git("https.proxy")}'");
        Check(File.Exists(activePath), "active.json 落盘", "active.json 缺失");

        string pac;
        using (var wc = new WebClient()) { pac = wc.DownloadString("http://127.0.0.1:18080/proxy.pac"); }
        Check(pac.Contains("FindProxyForURL") && pac.Contains("; DIRECT"), "PAC 内容含 DIRECT 兜底", "PAC 异常");

        foreach (string u in new[]
        {
            "https://github.com",
            "https://api.github.com/",
            "https://raw.githubusercontent.com/zhidian-cmd/gitport-github/main/LICENSE",
            "https://codeload.github.com/zhidian-cmd/gitport-github/tar.gz/refs/heads/main",
        })
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(u);
                req.Proxy = new WebProxy("http://127.0.0.1:18080");
                req.Timeout = 30000;
                req.UserAgent = "pi-test/1.0";
                using var resp = (HttpWebResponse)req.GetResponse();
                Check(true, $"代理连通 {u} → {(int)resp.StatusCode}", $"代理不通 {u}");
            }
            catch (Exception ex) { Check(false, "", $"代理不通 {u}: {ex.GetType().Name}"); }
        }

        // ---------- 2. 关闭 ----------
        svc.StopAccelerating();
        Check(AutoCfg() == originalAuto, "关闭后 AutoConfigUrl 还原", $"未还原: '{AutoCfg()}'");
        Check(Git("http.proxy") == gitOrigHttp && Git("https.proxy") == gitOrigHttps, "关闭后 git 还原",
            $"git http='{Git("http.proxy")}' (期望 '{gitOrigHttp}')");
        Check(!File.Exists(activePath), "关闭后 active.json 清除", "active.json 残留");
        Check(PortIdle(), "关闭后端口无监听", "端口仍在监听");

        // ---------- 3. 崩溃恢复（模拟：标记指向 18081 + 注册表指 18081 → RecoverIfStale） ----------
        string appData = Path.GetDirectoryName(activePath)!;
        using (var wk = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
        {
            wk.SetValue("AutoConfigUrl", "http://127.0.0.1:18081/proxy.pac", Microsoft.Win32.RegistryValueKind.String);
        }
        File.WriteAllText(activePath, System.Text.Json.JsonSerializer.Serialize(new ActiveState
        {
            Port = 18081,
            Proxy = new SystemProxyState(0, originalSrv, "", originalAuto),
            GitHttp = gitOrigHttp,
            GitHttps = gitOrigHttps,
        }));

        var svc2 = new AccelerationService();
        bool recovered = svc2.RecoverIfStale();
        Check(recovered, "RecoverIfStale 识别到残留", "没识别到残留");
        Check(AutoCfg() == originalAuto, "崩溃恢复还原 AutoConfigUrl", $"未还原: '{AutoCfg()}'");
        Check(Git("http.proxy") == gitOrigHttp, "崩溃恢复还原 git", $"git http='{Git("http.proxy")}' (期望 '{gitOrigHttp}')");
        Check(!File.Exists(activePath), "崩溃恢复清除标记", "标记残留");

        Console.WriteLine(_fails == 0 ? "==== 全部通过 ====" : $"==== {_fails} 项失败 ====");
        Console.Error.WriteLine("STEP3-done fails=" + _fails);
        return _fails == 0 ? 0 : 1;
    }
}