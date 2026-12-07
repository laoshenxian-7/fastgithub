using System.Windows;
using FastGitHub.Config;
using FastGitHub.Engine;

namespace FastGitHub.Shell;

/// <summary>启动即驻留系统托盘，主窗口默认不打开。</summary>
public partial class App : System.Windows.Application
{
    /// <summary>应用退出时托盘图标必须消失，所以这里自己管理生命周期。</summary>
    private sealed class Parts
    {
        public SettingsStore Store { get; set; } = new();
        public AppSettings Settings { get; set; } = new();
        public AccelerationService Acceleration { get; set; } = null!;
        public TrayIcon Tray { get; set; } = null!;
        public MainWindow? Window { get; set; }
    }

    private readonly Parts _parts = new();
    private Mutex? _instanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, @"Local\FastGitHub.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("程序已经在运行，请到任务栏托盘里操作。", "FastGitHub");
            Shutdown();
            return;
        }

        _parts.Settings = _parts.Store.Load();
        _parts.Acceleration = new AccelerationService(new ProxyConfigurator(new RegistryProxyStore()));
        _parts.Acceleration.StateChanged += (_, _) => Dispatcher.Invoke(SyncUi);

        _parts.Tray = new TrayIcon();
        _parts.Tray.ToggleRequested += ToggleAcceleration;
        _parts.Tray.ShowWindowRequested += ShowMainWindow;
        _parts.Tray.ExitRequested += ExitApplication;

        SyncUi();

        if (_parts.Settings.RememberLastState && _parts.Settings.LastEnabled)
        {
            try
            {
                _parts.Acceleration.StartAccelerating(_parts.Settings.Port);
            }
            catch (Exception)
            {
                // 上次没成功关干净或端口不通时，启动仍要能进到托盘。
            }

            SyncUi();
        }
    }

    private void ToggleAcceleration()
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                if (_parts.Acceleration.IsAccelerating)
                {
                    _parts.Acceleration.StopAccelerating();
                }
                else
                {
                    _parts.Acceleration.StartAccelerating(_parts.Settings.Port);
                }
            }
            catch (Exception ex)
            {
                // 开启失败必须保持「未加速」，不能把网络设置留在半开状态。
                System.Windows.MessageBox.Show($"开启加速没成功：网络设置保持原样。{ex.Message}", "FastGitHub");
            }

            SyncUi();
            SaveSettings();
        });
    }

    private void ShowMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            // 窗口被关闭后不能再 Show（IsLoaded=false），必须重建。
            if (_parts.Window is null || !_parts.Window.IsLoaded)
            {
                _parts.Window = new MainWindow(_parts.Acceleration, _parts.Settings, _parts.Store);
            }

            _parts.Window.Show();
            _parts.Window.WindowState = WindowState.Normal;
            _parts.Window.Activate();
        });
    }

    private void ExitApplication()
    {
        Dispatcher.Invoke(() => Shutdown());
    }

    private void SyncUi()
    {
        _parts.Tray.Update(_parts.Acceleration.IsAccelerating);
        _parts.Window?.SyncFromService();
    }

    private void SaveSettings()
    {
        _parts.Settings.LastEnabled = _parts.Acceleration.IsAccelerating;
        _parts.Store.Save(_parts.Settings);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SaveSettings();
        _parts.Acceleration.Dispose();
        _parts.Tray.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
