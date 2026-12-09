using System;
using System.Net;
using System.Net.Http;
using FastGitHub.Engine;

namespace FastGitHub.Shell;

/// <summary>
/// 加速服务：本地起一个 PAC 分流代理，并把它写进当前用户的系统代理（HKCU，无需管理员）
/// 与 git 全局代理；关闭/退出时精确还原，其余网络地址全程零影响。
/// </summary>
public sealed class AccelerationService : IDisposable
{
    private readonly DohResolver _resolver;
    private readonly ISystemProxyStore _proxyStore;
    private readonly ActiveStateFile _activeStateFile;
    private readonly ProxyConfigurator _systemProxy;
    private LocalProxy? _proxy;

    /// <summary>开/关操作互斥：连点不会双开端口、双写注册表。</summary>
    private readonly SemaphoreSlim _opGate = new(1, 1);

    public AccelerationService(
        ISystemProxyStore? proxyStore = null,
        ActiveStateFile? activeStateFile = null)
    {
        _resolver = new DohResolver(DohHttpClient.CreateClient);
        _proxyStore = proxyStore ?? new RegistryProxyStore();
        _activeStateFile = activeStateFile ?? new ActiveStateFile();
        _systemProxy = new ProxyConfigurator(_proxyStore);
    }

    public bool IsAccelerating { get; private set; }

    /// <summary>本地代理实际占用的端口。</summary>
    public int Port { get; private set; }

    public event EventHandler? StateChanged;

    /// <summary>启动时调用：上次进程没走干净（active.json 残留）就把系统代理与 git 还原回去。</summary>
    public bool RecoverIfStale()
    {
        ActiveState? stale = _activeStateFile.TryRead();
        if (stale is null)
        {
            return false;
        }

        stale.RestoreProxy(_proxyStore);
        _activeStateFile.Clear();
        return true;
    }

    public void StartAccelerating(int preferredPort)
    {
        _opGate.Wait();
        try
        {
            StartAcceleratingCore(preferredPort);
        }
        finally
        {
            _opGate.Release();
        }

        RaiseStateChanged();
    }

    /// <summary>后台跑整条开启流水线（git 进程、系统代理刷新都可能秒级），调用方 UI 线程不阻塞。</summary>
    public Task StartAcceleratingAsync(int preferredPort)
    {
        return Task.Run(async () =>
        {
            // 排队等待上一次开关跑完再执行：Interlocked 丢弃会让"关闭"被静默吞掉
            //（启动自动开启运行时用户点关闭，App 见 IsAccelerating=false 又调 Start，反复失败）。
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                StartAcceleratingCore(preferredPort);
            }
            catch (Exception)
            {
                IsAccelerating = false;
                Port = 0;
                throw;
            }
            finally
            {
                _opGate.Release();
            }

            RaiseStateChanged();
        });
    }

    public void StopAccelerating()
    {
        _opGate.Wait();
        try
        {
            StopAcceleratingCore();
        }
        finally
        {
            _opGate.Release();
        }

        RaiseStateChanged();
    }

    /// <summary>后台跑关闭流水线（git 还原 + 系统代理刷新）。</summary>
    public Task StopAcceleratingAsync()
    {
        return Task.Run(async () =>
        {
            await _opGate.WaitAsync().ConfigureAwait(false);
            try
            {
                StopAcceleratingCore();
            }
            finally
            {
                _opGate.Release();
            }

            RaiseStateChanged();
        });
    }

    /// <summary>
    /// 触发状态变更事件。必须在 <see cref="_opGate"/> 之外调用（状态已提交后），
    /// 且异常只记日志、不回滚已提交的状态：订阅者（UI）若抛错（如 Dispatcher 已关闭时
    /// Invoke 抛 TaskCanceledException），代理可能已启动、注册表已写——此时回滚会让
    /// IsAccelerating 与真实网络状态不一致。
    /// </summary>
    private void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // 订阅者异常不外抛、不回滚状态，只记日志。
            System.Diagnostics.Trace.WriteLine($"FastGitHub: StateChanged 订阅者异常（状态保持不变）: {ex.Message}");
        }
    }

    private void StartAcceleratingCore(int preferredPort)
    {
        // 幂等守卫：开启过程中再点一次"开启"会排队重跑一遍完整开启流水线。
        // 第二次 Enable 会读到自家 PAC，IsOwnPac 分支把备份的 AutoConfigUrl 置空，
        // 最终 Restore 会把用户原先的 PAC（如 clash 的 http://127.0.0.1:9090/pac）写成空串。
        if (IsAccelerating)
        {
            return;
        }

        // 先读用户原值：PAC 的非 GitHub 兜底分支要还回用户原本的手动代理，
        // 否则公司代理环境下开加速后其它站点失联。
        SystemProxyState original = _proxyStore.Read();

        var proxy = new LocalProxy(_resolver, preferredPort)
        {
            OriginalProxyServer = original.Server,
        };
        proxy.Start();

        try
        {
            // 开启前自检：本机端口必须能正常下发分流脚本，否则宁可不开。
            if (!IsPacServable(proxy.Port))
            {
                throw new InvalidOperationException("本机端口起来了，但分流脚本没能正常下发，已取消开启。");
            }

            int port = proxy.Port;
            // 持久化还原载荷后再动注册表：进程中途崩了，下次启动也能还原。
            _activeStateFile.Write(port, original);

            _systemProxy.Enable(port);
        }
        catch (Exception)
        {
            // 写了一半就全数回退，绝不把网络设置留在半开状态。
            _activeStateFile.Clear();
            _systemProxy.Restore();
            proxy.Dispose();
            throw;
        }

        _proxy = proxy;
        Port = proxy.Port;
        IsAccelerating = true;
        // 状态已提交（_proxy/Port/IsAccelerating）。事件不在这里发：本方法持有 _opGate，
        // 同步触发 StateChanged 会让订阅者（UI 线程）反向等待本线程，退出时形成死锁。
        // 事件改由公共入口在 _opGate.Release() 之后触发（见 RaiseStateChanged）。
    }

    private void StopAcceleratingCore()
    {
        if (!IsAccelerating)
        {
            return;
        }

        _systemProxy.Restore();
        _activeStateFile.Clear();
        _proxy?.Dispose();
        _proxy = null;
        IsAccelerating = false;
        // 同上：事件移到 _opGate 之外触发，避免持锁时同步回调订阅者造成死锁。
    }

    /// <summary>异常兜底（panic 护栏调用）：只还原系统设置，不等代理收尾。</summary>
    public void RestoreSystemState()
    {
        if (!IsAccelerating)
        {
            return;
        }

        try
        {
            _systemProxy.Restore();
            _activeStateFile.Clear();
        }
        catch (Exception)
        {
            // best effort：护栏里不能再抛。
        }

        // 护栏必须连代理一起释放，否则崩溃后监听端口和体检定时器留在进程里。
        try
        {
            _proxy?.Dispose();
        }
        catch (Exception)
        {
            // best effort：护栏里不能再抛。
        }

        _proxy = null;
        Port = 0;
        IsAccelerating = false;
    }

    /// <summary>自检：从本机端口取一次分流脚本，必须拿到 200 和脚本内容。</summary>
    private static bool IsPacServable(int port)
    {
        try
        {
            // UseProxy=false：自检必须直连本机端口，不能被系统代理拐走。
            using var handler = new SocketsHttpHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            using var response = http.GetAsync($"http://127.0.0.1:{port}/proxy.pac").GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return body.Contains("FindProxyForURL");
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        // 不依赖 IsAccelerating 标志：崩溃护栏可能已把它置 false 但进程仍在跑，
        // 只要 _proxy 还在就得走完整关闭流水线（还原注册表/git + 释放监听与定时器）。
        if (_proxy is not null)
        {
            // Dispose 通常在 UI 线程的 OnExit 里被调。不能同步死等 _opGate：
            // 后台开/关流水线可能仍持有信号量（git 进程、系统代理刷新，秒级），
            // 同步 Wait 会把退出流程永久挂死。给一个超时兜底：2s 内拿到锁就走完整
            // 关闭流水线；拿不到（后台还在收尾）就放弃等待，避免进程退出被卡住。
            if (_opGate.Wait(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    StopAcceleratingCore();
                }
                finally
                {
                    _opGate.Release();
                }
            }
        }

        _opGate.Dispose();
        _resolver.Dispose();
    }
}
