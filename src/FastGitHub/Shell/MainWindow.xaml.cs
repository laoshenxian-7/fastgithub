using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using FastGitHub.Config;

namespace FastGitHub.Shell;

/// <summary>唯一的主窗口：加速开关 + 打开 GitHub + 端口设置。</summary>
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

        // 设置窗口图标（任务栏显示）——保存为 .ico 格式，和托盘图标一致。
        // ICO 是容器格式：必须走 IconBitmapDecoder（BitmapImage 会把它当 BMP
        // 误解析出乱码像素——任务栏图标显示异常的根因）。OnLoad：解码时像素
        // 拷入内存，之后 dispose 流是安全的（默认惰性解码持有流引用）。
        var icon = TrayIcon.CreateIcon(Color.FromArgb(46, 168, 79));
        using var ms = new MemoryStream();
        icon.Save(ms);
        ms.Position = 0;
        var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
            ms,
            System.Windows.Media.Imaging.BitmapCreateOptions.None,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        Icon = decoder.Frames[0];
        icon.Dispose();

        PortBox.Text = settings.Port.ToString();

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
        ToggleSwitch.IsEnabled = false; // 操作期间禁用开关，防止连点触发互斥丢弃/重复操作。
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
                try
                {
                    // 成功/失败都按服务实际状态同步：失败时服务已回滚到真实状态，
                    // SyncFromService 据此区分开/关失败，不再硬编码相反状态。
                    SyncFromService();
                    if (error is not null)
                    {
                        LastProbeText.Text = error.Message;
                    }

                    SaveSettings();
                }
                finally
                {
                    ToggleSwitch.IsEnabled = true;
                }
            });
        });
    }

    private void OpenGithubButton_Click(object sender, RoutedEventArgs e)
    {
        if (_acceleration.IsAccelerating)
        {
            StatusText.Text = $"加速中（端口 {_acceleration.Port}），GitHub 流量已自动加速。";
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

        _settings.LastEnabled = _acceleration.IsAccelerating;
        _store.Save(_settings);
    }
}
