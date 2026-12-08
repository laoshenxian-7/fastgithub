using System.Diagnostics;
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

        bool turningOn = ToggleSwitch.IsChecked == true;
        int port = _settings.Port;

        // 开关流水线放线程池（git 进程、系统代理刷新都可能秒级），点完立刻有响应。
        ToggleSwitch.Content = turningOn ? "正在开启…" : "正在关闭…";
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                if (turningOn)
                {
                    await _acceleration.StartAcceleratingAsync(port);
                }
                else
                {
                    await _acceleration.StopAcceleratingAsync();
                }
            }
            catch (Exception ex)
            {
                error = ex; // 服务内部已回滚，不会把设置留在半开状态。
            }

            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                _syncing = true;
                try
                {
                    if (error is not null)
                    {
                        ToggleSwitch.IsChecked = false;
                        ToggleSwitch.Content = "开启加速";
                        StatusText.Text = "未加速";
                        LastProbeText.Text = error.Message;
                    }
                    else
                    {
                        SyncFromService();
                    }

                    SaveSettings();
                }
                finally
                {
                    _syncing = false;
                }
            });
        });
    }

    private void OpenGithubButton_Click(object sender, RoutedEventArgs e)
    {
        if (_acceleration.IsAccelerating)
        {
            StatusText.Text = $"加速中（本机端口 {_acceleration.Port}），浏览器与 git 的 GitHub 流量已自动加速。";
        }
        else
        {
            StatusText.Text = "未加速：先点上面开启加速，再打开 GitHub 会快很多。";
        }

        try
        {
            // 默认浏览器打开；开启加速时系统代理 PAC 会把 GitHub 流量自动引到本地代理。
            Process.Start(new ProcessStartInfo("https://github.com") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"没打开浏览器：{ex.Message}";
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
        if (int.TryParse(PortBox.Text, out int port) && port is > 0 and <= 65535)
        {
            _settings.Port = port;
        }
        else
        {
            LastProbeText.Text = "端口需是 1~65535 之间的数字，这次没保存。";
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
