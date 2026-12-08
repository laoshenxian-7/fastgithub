using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FastGitHub.Engine;

/// <summary>系统代理的完整用户级取值；PAC 只写 AutoConfigUrl，ProxyEnable 为 0（PAC 模式）。</summary>
public sealed record SystemProxyState(int Enable, string Server, string Override, string AutoConfigUrl);

/// <summary>系统代理读写口；实现只允许落在当前用户范围内（HKCU）。</summary>
public interface ISystemProxyStore
{
    SystemProxyState Read();
    void Write(SystemProxyState state);
    void NotifySettingsChanged();
}

/// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings（用户级，无需管理员）。</summary>
public sealed class RegistryProxyStore : ISystemProxyStore
{
    private const string SettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public SystemProxyState Read()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath)
            ?? throw new InvalidOperationException("读不到当前用户的网络设置");

        return new SystemProxyState(
            (int)(key.GetValue("ProxyEnable") is int enable ? enable : 0),
            key.GetValue("ProxyServer") is string server ? server : string.Empty,
            key.GetValue("ProxyOverride") is string override_ ? override_ : string.Empty,
            key.GetValue("AutoConfigUrl") is string autoConfig ? autoConfig : string.Empty);
    }

    public void Write(SystemProxyState state)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true)
            ?? throw new InvalidOperationException("打不开当前用户的网络设置");

        key.SetValue("ProxyEnable", state.Enable, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", state.Server, RegistryValueKind.String);
        key.SetValue("ProxyOverride", state.Override, RegistryValueKind.String);
        key.SetValue("AutoConfigUrl", state.AutoConfigUrl, RegistryValueKind.String);
    }

    /// <summary>通知系统刷新，浏览器和已打开的程序才会立刻用上。</summary>
    public void NotifySettingsChanged()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}

/// <summary>
/// 一键把当前用户的系统代理切到本地 PAC 分流脚本（写 AutoConfigUrl），并可恢复成原值。
/// 只动 AutoConfigUrl 一条（还原前判归属），ProxyServer/ProxyOverride 原样备份原样写回，别人设的代理不碰。
/// </summary>
public sealed class ProxyConfigurator
{
    private readonly ISystemProxyStore _store;
    private SystemProxyState? _original;
    private string? _pacUrl;

    public ProxyConfigurator(ISystemProxyStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public bool IsEnabled { get; private set; }

    /// <summary>当前写入的 PAC 地址（还原判归属用）。</summary>
    public string? PacUrl => _pacUrl;

    public void Enable(int port)
    {
        _original ??= _store.Read();
        _pacUrl = $"http://127.0.0.1:{port}/proxy.pac";
        // PAC 只写 AutoConfigUrl（自动代理脚本专用字段）；ProxyServer 保持原值不动。
        // 把 PAC URL 写进 ProxyServer 会让浏览器把它当代理地址解析，所有网页都打不开。
        _store.Write(new SystemProxyState(0, _original.Server, _original.Override, _pacUrl));
        _store.NotifySettingsChanged();
        IsEnabled = true;
    }

    public void Restore()
    {
        // 没写过，或 AutoConfigUrl 已被别人改过——不动注册表，只清自身状态。
        if (_original is null || !string.Equals(_store.Read().AutoConfigUrl, _pacUrl, StringComparison.OrdinalIgnoreCase))
        {
            _original = null;
            _pacUrl = null;
            IsEnabled = false;
            return;
        }

        _store.Write(_original);
        _store.NotifySettingsChanged();
        _original = null;
        _pacUrl = null;
        IsEnabled = false;
    }
}

/// <summary>git 代理命令执行口（测试可 mock）。</summary>
public interface IGitRunner
{
    /// <summary>执行 git 命令，返回 (stdout, 退出码)；找不到 git 时退出码非 0 且 stdout 为空。</summary>
    (string Output, int ExitCode) Run(params string[] args);
}

/// <summary>默认实现：调系统 git。CreateNoWindow=true：GUI 程序拉起的 console 子进程不闪窗。</summary>
public sealed class SystemGitRunner : IGitRunner
{
    public (string Output, int ExitCode) Run(params string[] args)
    {
        try
        {
            var startInfo = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                CreateNoWindow = true, // CREATE_NO_WINDOW：不弹控制台窗口。
                RedirectStandardOutput = true,
            };
            foreach (string argument in args)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return (output, process.ExitCode);
        }
        catch (Exception)
        {
            return (string.Empty, -1); // 没装 git / 起不来：当作“原本没设”。
        }
    }
}

/// <summary>git 全局 http.proxy / https.proxy 的接管与还原；git CLI 只访问 GitHub 域名，直给 host:port 是安全的。</summary>
public sealed class GitProxyConfigurator
{
    private readonly IGitRunner _git;
    private (string Http, string Https)? _backup;

    public GitProxyConfigurator(IGitRunner git)
    {
        _git = git ?? throw new ArgumentNullException(nameof(git));
    }

    public bool IsEnabled { get; private set; }

    public void Enable(int port)
    {
        _backup ??= ReadAll();
        string server = $"http://127.0.0.1:{port}";
        _git.Run("config", "--global", "http.proxy", server);
        _git.Run("config", "--global", "https.proxy", server);
        IsEnabled = true;
    }

    public void Restore()
    {
        if (_backup is null)
        {
            return;
        }

        RestoreValues(_git, _backup.Value.Http, _backup.Value.Https);
        _backup = null;
        IsEnabled = false;
    }

    /// <summary>崩溃恢复：用上次持久化的原值还原 git 配置（空串 = 原本没设，要 unset）。</summary>
    public static void RestoreFromBackup(IGitRunner git, string http, string https)
    {
        RestoreValues(git, http, https);
    }

    private (string Http, string Https) ReadAll()
    {
        return (ReadValue("http.proxy"), ReadValue("https.proxy"));
    }

    private static void RestoreValues(IGitRunner git, string http, string https)
    {
        SetOrUnset(git, "http.proxy", http);
        SetOrUnset(git, "https.proxy", https);
    }

    private static void SetOrUnset(IGitRunner git, string key, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            git.Run("config", "--global", "--unset", key);
        }
        else
        {
            git.Run("config", "--global", key, value);
        }
    }

    private string ReadValue(string key)
    {
        var (output, exitCode) = _git.Run("config", "--global", key);
        return exitCode == 0 ? output : string.Empty;
    }
}

/// <summary>
/// 半开状态标记：写注册表/git 之前持久化完整还原载荷，进程崩溃也能在下次启动时恢复。
/// </summary>
public sealed class ActiveStateFile
{
    private readonly string _path;

    public ActiveStateFile(string? path = null)
    {
        _path = path ?? Path.Combine(SettingsStorePath(), "active.json");
    }

    private static string SettingsStorePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastGitHub");

    public void Write(int port, SystemProxyState proxyBackup, string gitHttp, string gitHttps)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var state = new ActiveState
        {
            Port = port,
            Proxy = proxyBackup,
            GitHttp = gitHttp,
            GitHttps = gitHttps,
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(state, Options));
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public ActiveState? TryRead()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            var payload = JsonSerializer.Deserialize<ActiveState>(File.ReadAllText(_path), Options);
            return payload is { Port: > 0 } ? payload : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>持久化的还原载荷。</summary>
public sealed class ActiveState
{
    public int Port { get; set; }

    /// <summary>写 PAC 之前读到的系统代理原值。</summary>
    public SystemProxyState Proxy { get; set; } = new(0, string.Empty, string.Empty, string.Empty);

    /// <summary>写代理之前 git http.proxy 原值（空串 = 原本没设）。</summary>
    public string GitHttp { get; set; } = string.Empty;

    public string GitHttps { get; set; } = string.Empty;

    /// <summary>用载荷还原系统代理；当前 AutoConfigUrl 不是我们写的 PAC 时不动注册表。</summary>
    public void RestoreProxy(ISystemProxyStore store)
    {
        if (!string.Equals(store.Read().AutoConfigUrl, $"http://127.0.0.1:{Port}/proxy.pac", StringComparison.OrdinalIgnoreCase))
        {
            return; // 已被别的程序接管，不覆盖别人的设置。
        }

        store.Write(Proxy);
        store.NotifySettingsChanged();
    }
}
