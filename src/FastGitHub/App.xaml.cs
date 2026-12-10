using System.Runtime.InteropServices;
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
    private System.Threading.Timer? _trimTimer;

    /// <summary>已挂 Closed 处理器的窗口实例（防止同一窗口反复 Show 时重复挂）。</summary>
    private MainWindow? _closedHookedWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, @"Local\FastGitHub.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("程序已经在运行，请到任务栏托盘里操作。", "FastGitHub");
            // 直接退出进程，不经过 WPF 的 Shutdown/OnExit 流程：此时 _parts.Acceleration、
            // _parts.Tray 还没赋值（仍是 null!），走 OnExit 会先 SaveSettings 读
            // _parts.Acceleration.IsAccelerating 而 NRE 崩溃。第二个实例没有任何要清理的资源。
            Environment.Exit(0);
            return;
        }

        _parts.Settings = _parts.Store.Load();
        _parts.Acceleration = new AccelerationService();
        // 用 BeginInvoke（异步投递）而非 Invoke（同步阻塞）：后台开/关流水线触发
        // StateChanged 时若同步 Invoke，UI 线程正在 OnExit 里等 _opGate，后台线程又等
        // UI 线程处理事件，进程会永久挂死。异步投递不阻塞后台线程，退出时能正常收尾。
        _parts.Acceleration.StateChanged += (_, _) => Dispatcher.BeginInvoke(SyncUi);

        // 崩溃兜底第三层 + 自动开启：串行执行——先还原上次残留，再决定是否自动开启。
        // 不能并发：否则开启流程会把残留的 PAC 值当成原值备份，之后退出还原时又把 PAC
        // 写回去，用户被留在指向死端口的状态。
        _ = Task.Run(async () =>
        {
            // recover 失败不能 fault 掉整个后台任务（否则随后的自动开启被静默跳过）：
            // 包 try 记日志，auto-start 照常执行；残留的 active.json 留给下次启动再试。
            try
            {
                _parts.Acceleration.RecoverIfStale();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"FastGitHub: 启动恢复上次残留状态失败（不阻塞自动开启）: {ex.Message}");
            }

            if (_parts.Settings.LastEnabled)
            {
                // 后台开启，别卡启动（git 进程 + 系统代理刷新都可能秒级）。
                try
                {
                    await _parts.Acceleration.StartAcceleratingAsync(_parts.Settings.Port);
                    Dispatcher.Invoke(SyncUi);
                    Dispatcher.Invoke(SaveSettings);
                }
                catch (Exception)
                {
                    // 持久失败（端口被占等）：SaveSettings 从 IsAccelerating 派生
                    // LastEnabled（失败时必为 false）并落盘——否则每次开机都静默重试
                    // 且无任何提示，用户无从得知为何"未加速"。
                    Dispatcher.Invoke(SyncUi);
                    Dispatcher.Invoke(SaveSettings);
                }
            }
        });

        // 崩溃兜底第一层：未处理异常先还原网络设置再退，绝不把 PAC 指向死端口。
        DispatcherUnhandledException += (_, e) => { _parts.Acceleration.RestoreSystemState(); e.Handled = true; Shutdown(); };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _parts.Acceleration.RestoreSystemState();
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();

        _parts.Tray = new TrayIcon();
        _parts.Tray.ToggleRequested += ToggleAcceleration;
        _parts.Tray.ShowWindowRequested += ShowMainWindow;
        _parts.Tray.ExitRequested += ExitApplication;

        // 空闲时把工作集还给系统，避免托盘常驻进程长期占着内存。
        _trimTimer = new System.Threading.Timer(MaybeTrim, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));

        SyncUi();

        // 启动时显示主窗口，让程序出现在任务栏。
        ShowMainWindow();
    }

    /// <summary>主窗口关闭（可再 Show 复用）时清引用；每个窗口实例的 Closed 处理器只挂一次。</summary>
    private void WindowOnClosed(object? sender, EventArgs e)
    {
        _parts.Window = null;
    }

    private void ToggleAcceleration()
    {
        // 开关流水线（git 进程、系统代理刷新）放线程池跑，UI 与托盘不卡。
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                if (_parts.Acceleration.IsAccelerating)
                {
                    await _parts.Acceleration.StopAcceleratingAsync();
                }
                else
                {
                    await _parts.Acceleration.StartAcceleratingAsync(_parts.Settings.Port);
                }
            }
            catch (Exception ex)
            {
                error = ex; // 服务内部已回滚全部设置，不会留在半开状态。
            }

            Dispatcher.Invoke(() =>
            {
                if (error is not null)
                {
                    System.Windows.MessageBox.Show($"开启加速没成功：{error.Message}", "FastGitHub");
                }

                SyncUi();
                SaveSettings();
            });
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
            // 窗口会被复用（关闭只把引用置 null，再点托盘又 Show 同一窗口），Closed 处理器
            // 只能在每个窗口实例上挂一次：每次 Show 都 += 会累积出一堆处理器（每次关闭都
            // 白置一次引用，随窗口复用越积越多）。记住已挂钩的窗口实例，换新窗口才重挂。
            if (!ReferenceEquals(_closedHookedWindow, _parts.Window))
            {
                _parts.Window.Closed += WindowOnClosed;
                _closedHookedWindow = _parts.Window;
            }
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
        _trimTimer?.Dispose();
        // 全程判空兜底：极早退出的路径（如单实例检查失败）这些部件可能还没赋值。
        try
        {
            if (_parts.Acceleration is not null)
            {
                SaveSettings();
                _parts.Acceleration.Dispose(); // 内部还原注册表若抛异常，不能连累托盘/mutex 清理。
            }
        }
        finally
        {
            // Dispose 抛错也要清托盘图标、放 mutex——否则图标残留到重启。
            _parts.Tray?.Dispose();
            _instanceMutex?.Dispose();
        }
        base.OnExit(e);
    }

    private void MaybeTrim(object? _)
    {
        // 无活跃隧道时把工作集还给 OS；不做 GC.Collect，避免冻结 UI 线程。
        if (_parts.Acceleration.IsAccelerating)
        {
            return;
        }

        SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
}
