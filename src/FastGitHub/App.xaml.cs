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
        _parts.Acceleration = new AccelerationService();
        _parts.Acceleration.StateChanged += (_, _) => Dispatcher.Invoke(SyncUi);

        // 崩溃兜底第三层：上次没走干净（active.json 残留）就把系统代理与 git 还原回去。
        _parts.Acceleration.RecoverIfStale();

        // 崩溃兜底第一层：未处理异常先还原网络设置再退，绝不把 PAC 指向死端口。
        DispatcherUnhandledException += (_, e) => { _parts.Acceleration.RestoreSystemState(); e.Handled = true; Shutdown(); };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _parts.Acceleration.RestoreSystemState();
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();

        _parts.Tray = new TrayIcon();
        _parts.Tray.ToggleRequested += ToggleAcceleration;
        _parts.Tray.ShowWindowRequested += ShowMainWindow;
        _parts.Tray.ExitRequested += ExitApplication;
        _parts.Tray.CopyGitCommandsRequested += CopyGitCommands;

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
                // 开启失败必须保持「未加速」，服务内部已回滚全部设置。
                System.Windows.MessageBox.Show($"开启加速没成功：{ex.Message}", "FastGitHub");
            }

            SyncUi();
            SaveSettings();
        });
    }

    private void CopyGitCommands()
    {
        Dispatcher.Invoke(() =>
        {
            int port = _parts.Acceleration.IsAccelerating ? _parts.Acceleration.Port : _parts.Settings.Port;
            string commands =
                $"git config --global http.proxy http://127.0.0.1:{port}\n" +
                $"git config --global https.proxy http://127.0.0.1:{port}";
            System.Windows.Clipboard.SetText(commands);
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
