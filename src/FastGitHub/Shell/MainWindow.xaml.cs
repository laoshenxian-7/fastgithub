using System.Windows;
using FastGitHub.Config;
using FastGitHub.Engine;

namespace FastGitHub.Shell;

/// <summary>状态表里的一行（把 bool 和耗时拼成直白文字）。</summary>
public sealed class StatusRow
{
    public string Host { get; init; } = string.Empty;
    public string Direct { get; init; } = string.Empty;
    public string Accelerated { get; init; } = string.Empty;
}

/// <summary>唯一的主窗口：加速开关 + 5 个域名状态 + 连通性检测。</summary>
public partial class MainWindow : Window
{
    private readonly AccelerationService _acceleration;
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private bool _syncing;

    public MainWindow(AccelerationService acceleration, AppSettings settings, SettingsStore store)
    {
        _acceleration = acceleration;
        _settings = settings;
        _store = store;

        InitializeComponent();

        PortBox.Text = settings.Port.ToString();
        RememberCheck.IsChecked = settings.RememberLastState;
        StatusList.ItemsSource = ConnectivityProbe.TargetHosts
            .Select(host => new StatusRow { Host = host, Direct = "未检测", Accelerated = "未检测" })
            .ToList();

        SyncFromService();
    }

    /// <summary>把服务当前状态同步到界面上（来自托盘或自身操作）。</summary>
    public void SyncFromService()
    {
        bool on = _acceleration.IsAccelerating;
        _syncing = true;
        try
        {
            ToggleSwitch.IsChecked = on;
            ToggleSwitch.Content = on ? "关闭加速" : "开启加速";
            StatusText.Text = on ? $"已加速（本机端口 {_acceleration.Port}）" : "未加速";
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ToggleSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing)
        {
            return;
        }

        try
        {
            if (ToggleSwitch.IsChecked == true)
            {
                _acceleration.StartAccelerating(_settings.Port);
                ToggleSwitch.Content = "关闭加速";
            }
            else
            {
                _acceleration.StopAccelerating();
                ToggleSwitch.Content = "开启加速";
            }
        }
        catch (Exception ex)
        {
            // 开启失败必须回退到「未加速」，绝不让网络设置停在半开状态。
            ToggleSwitch.IsChecked = false;
            ToggleSwitch.Content = "开启加速";
            StatusText.Text = "未加速";
            LastProbeText.Text = ex.Message;
            return;
        }

        SyncFromService();
        SaveSettings();
    }

    private void OpenBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_acceleration.IsAccelerating)
        {
            StatusText.Text = "先开启加速，再用这个按钮打开。";
            return;
        }

        string proxy = $"http://127.0.0.1:{_acceleration.Port}/proxy.pac";
        if (!BrowserLauncher.TryLaunch("https://github.com", proxy))
        {
            LastProbeText.Text = "没找到 Edge 或 Chrome，无法用加速浏览器打开。";
        }
    }

    private async void ProbeButton_Click(object sender, RoutedEventArgs e)
    {
        ProbeButton.IsEnabled = false;
        LastProbeText.Text = "正在检测…";
        try
        {
            IReadOnlyList<HostProbeResult> results = await _acceleration.ProbeAsync();
            StatusList.ItemsSource = results.Select(ToRow).ToList();
            LastProbeText.Text = $"检测完成 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            LastProbeText.Text = $"这次检测没完成：{ex.Message}";
        }
        finally
        {
            ProbeButton.IsEnabled = true;
        }
    }

    private void RememberCheck_Changed(object sender, RoutedEventArgs e)
    {
        SaveSettings();
    }

    private void PortBox_LostFocus(object sender, RoutedEventArgs e)
    {
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (int.TryParse(PortBox.Text, out int port))
        {
            _settings.Port = port;
        }

        _settings.RememberLastState = RememberCheck.IsChecked == true;
        _settings.LastEnabled = _acceleration.IsAccelerating;
        _store.Save(_settings);
    }

    private static StatusRow ToRow(HostProbeResult result)
    {
        return new StatusRow
        {
            Host = result.Host,
            Direct = Format(result.DirectOk, result.DirectMs),
            Accelerated = Format(result.ViaProxyOk, result.ViaProxyMs),
        };
    }

    private static string Format(bool ok, int? milliseconds)
    {
        return ok ? $"✅ {milliseconds} 毫秒" : "❌ 打不开";
    }
}
