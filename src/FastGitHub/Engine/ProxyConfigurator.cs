using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FastGitHub.Engine;

/// <summary>系统代理的当前取值（Enable 为 0 表示未启用）。</summary>
public sealed record SystemProxyState(int Enable, string Server);

/// <summary>系统代理读写口；实现只允许落在当前用户范围内。</summary>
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
            (string?)key.GetValue("ProxyServer") ?? string.Empty);
    }

    public void Write(SystemProxyState state)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, writable: true)
            ?? throw new InvalidOperationException("打不开当前用户的网络设置");

        key.SetValue("ProxyEnable", state.Enable, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", state.Server, RegistryValueKind.String);
    }

    /// <summary>通知系统刷新，浏览器和已打开的程序才会立刻用上。</summary>
    public void NotifySettingsChanged()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}

/// <summary>一键把当前用户的系统代理指到本地端口，并可恢复成原值。</summary>
public sealed class ProxyConfigurator
{
    private readonly ISystemProxyStore _store;
    private SystemProxyState? _original;

    public ProxyConfigurator(ISystemProxyStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public bool IsEnabled { get; private set; }

    public void Enable(int port)
    {
        _original ??= _store.Read();
        // PAC 分流：GitHub 域名走本程序加速，其余流量直连，避免拖慢其他网站。
        _store.Write(new SystemProxyState(1, $"http://127.0.0.1:{port}/proxy.pac"));
        _store.NotifySettingsChanged();
        IsEnabled = true;
    }

    public void Restore()
    {
        if (_original is null)
        {
            return;
        }

        _store.Write(_original);
        _store.NotifySettingsChanged();
        _original = null;
        IsEnabled = false;
    }
}
