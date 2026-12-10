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
        SystemProxyState current = _store.Read();
        // 残留自家 PAC（active.json 丢失但注册表还指着自己）按空值处理，不当作用户原值备份，
        // 否则 Restore 会把自家 PAC 原样写回，用户被留在指向死端口的状态。
        if (IsOwnPac(current.AutoConfigUrl))
        {
            current = current with { AutoConfigUrl = string.Empty };
        }
        _original = current;
        _pacUrl = $"http://127.0.0.1:{port}/proxy.pac";
        // PAC 只写 AutoConfigUrl（自动代理脚本专用字段）；ProxyServer 保持原值不动。
        // 把 PAC URL 写进 ProxyServer 会让浏览器把它当代理地址解析，所有网页都打不开。
        _store.Write(new SystemProxyState(0, _original.Server, _original.Override, _pacUrl));
        _store.NotifySettingsChanged();
        IsEnabled = true;
    }

    /// <summary>判断自动代理脚本是否为本程序自家 PAC（127.0.0.1 + /proxy.pac）。</summary>
    private static bool IsOwnPac(string? autoConfigUrl)
    {
        if (string.IsNullOrEmpty(autoConfigUrl))
        {
            return false;
        }

        return Uri.TryCreate(autoConfigUrl, UriKind.Absolute, out Uri? uri)
            && string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.Equals("/proxy.pac", StringComparison.OrdinalIgnoreCase);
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

/// <summary>
/// 半开状态标记：写注册表/git 之前持久化完整还原载荷，进程崩溃也能在下次启动时恢复。
/// 默认落在 exe 同目录（程序数据集中）；TryRead 兼容旧版本 %AppData%\FastGitHub\ 位置。
/// </summary>
public sealed class ActiveStateFile
{
    private readonly string _path;

    /// <summary>主路径：exe 同目录 active.json。</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "active.json");

    /// <summary>旧版本路径：%AppData%\FastGitHub\active.json（迁移期兼容读取）。可注入——测试隔离用。</summary>
    public string LegacyPath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastGitHub", "active.json");

    public ActiveStateFile(string? path = null)
    {
        _path = path ?? DefaultPath;
    }

    public void Write(int port, SystemProxyState proxyBackup)
    {
        var state = new ActiveState
        {
            Port = port,
            Proxy = proxyBackup,
        };
        try
        {
            AtomicWrite(_path, JsonSerializer.Serialize(state, Options));
        }
        catch (Exception)
        {
            // exe 同目录不可写：回退旧目录——崩溃恢复载荷必须落盘，否则进程崩了没人还原。
            AtomicWrite(LegacyPath, JsonSerializer.Serialize(state, Options));
        }
    }

    /// <summary>原子写入：先写临时文件再替换目标，避免中途被杀留下截断的 JSON。
    /// 写入/替换中途失败（磁盘满/被锁）时清掉截断的 .tmp 再上抛——不留垃圾文件，
    /// 由调用方决定回退路径。</summary>
    private static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            if (File.Exists(path))
            {
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch (Exception)
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception)
            {
                // 删不掉就算了，原异常继续上抛。
            }

            throw;
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public ActiveState? TryRead()
    {
        // 主路径（exe 同目录）优先；旧版本残留（%AppData%）兼容读取——
        // 升级后进程若在写新文件前就崩了，崩溃恢复仍能读到旧载荷。
        foreach (string candidate in new[] { _path, LegacyPath })
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var payload = JsonSerializer.Deserialize<ActiveState>(File.ReadAllText(candidate), Options);
                if (payload is { Port: > 0 })
                {
                    return payload;
                }
            }
            catch (Exception)
            {
                // 单个路径读不动：试下一个。
            }
        }

        return null;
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
