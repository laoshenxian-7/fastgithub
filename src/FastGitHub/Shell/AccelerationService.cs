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
    /// <remarks>
    /// 必须和开/关流水线共用 <see cref="_opGate"/>：App 后台线程里 recover 之后紧跟自动开启，
    /// 若 recover 不持锁，它会与启动自动开启/用户点开启交错读写注册表（recover 还原旧值与
    /// Enable 写新值互相覆盖）。持锁后自动开启的 Enable 排队等 recover 完成——正是想要的串行化。
    /// 不会死锁：recover 不触发 StateChanged（无反向 UI 等待），且调用方在后台线程、同步等待
    /// 不冻结 UI；给一个 2s 超时兜底，极端情况下放弃 recover 让自动开启照常进行（active.json
    /// 留给下次启动再试）。本方法也不抛注册表异常——失败只记日志、返回 false，不阻塞自动开启。
    /// </remarks>
    public bool RecoverIfStale()
    {
        if (!_opGate.Wait(TimeSpan.FromSeconds(2)))
        {
            System.Diagnostics.Trace.WriteLine("FastGitHub: RecoverIfStale 等待开关锁超时，跳过本次恢复。");
            return false;
        }

        try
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
        catch (Exception ex)
        {
            // 注册表读写失败不外抛：fault 掉后台任务会静默跳过随后的自动开启。
            System.Diagnostics.Trace.WriteLine($"FastGitHub: 恢复上次残留状态失败（不阻塞自动开启）: {ex.Message}");
            return false;
        }
        finally
        {
            _opGate.Release();
        }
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

        // 先读用户原值：PAC 的非 GitHub 兜底分支要还回用户原本的出网方式，
        // 否则公司代理环境下开加速后其它站点失联。
        SystemProxyState original = _proxyStore.Read();

        var proxy = new LocalProxy(_resolver, preferredPort)
        {
            OriginalProxyServer = EffectiveOriginProxy(original),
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

    /// <summary>
    /// 计算开加速前用户的"实际出网方式"，供 PAC 的非 GitHub 兜底分支使用：
    /// 有 AutoConfigUrl 视作用户原本走 PAC 脚本（记为 pac 形态，加速期间非 GitHub 流量仍交给原脚本）；
    /// 否则 ProxyEnable=1 才是手动代理（用其 Server）；两者皆无为纯禁用，记 DIRECT。
    /// 只取 Server 不看 ProxyEnable/AutoConfigUrl 会把 PAC 用户的兜底钉成手动代理地址、
    /// 把禁用用户的兜底钉成残留的死地址。
    /// </summary>
    public static string EffectiveOriginProxy(SystemProxyState original)
    {
        if (!string.IsNullOrWhiteSpace(original.AutoConfigUrl))
        {
            return $"{LocalProxy.PacFallbackPrefix}{original.AutoConfigUrl.Trim()}";
        }

        return original.Enable == 1 ? original.Server.Trim() : string.Empty;
    }

    private void StopAcceleratingCore()
    {
        if (!IsAccelerating)
        {
            return;
        }

        try
        {
            _systemProxy.Restore();
        }
        finally
        {
            // Restore 抛错（注册表读失败等）也不能让端口/体检定时器/状态卡在半开：
            // 状态收尾放 finally 无条件执行，异常本身继续向外抛（调用方会提示用户）。
            _activeStateFile.Clear();
            _proxy?.Dispose();
            _proxy = null;
            IsAccelerating = false;
        }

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
        //
        // 无条件先抢 _opGate（不再以 _proxy 非空为前提）：_proxy 为空有两种情况——
        // "从没开过"或"开过又停过"（收尾已完成），以及"开启流水线正在跑、还没走到
        // _proxy = proxy 那一行"。只有拿到锁才能区分：锁在手里说明没有流水线在跑。
        // 不做这个区分的话，"开过→停过→退出"这条最常见的路径虽然可安全释放 _resolver/_opGate，
        // 也会被一并跳过、白扔两个托管资源。
        //
        // Dispose 通常在 UI 线程的 OnExit 里被调。不能同步死等 _opGate：
        // 后台开/关流水线可能仍持有信号量（git 进程、系统代理刷新，秒级），
        // 同步 Wait 会把退出流程永久挂死。给一个超时兜底：2s 内拿到锁就走完整
        // 关闭流水线；拿不到（后台还在收尾）就放弃等待，避免进程退出被卡住。
        if (_opGate.Wait(TimeSpan.FromSeconds(2)))
        {
            try
            {
                // _proxy 为空时是纯空转（StopAcceleratingCore 内部按 IsAccelerating 守卫）。
                StopAcceleratingCore();
            }
            finally
            {
                _opGate.Release();
            }

            // 正常路径：锁已回到自己手里，后台流水线不再持有，安全释放。
            _opGate.Dispose();
            _resolver.Dispose();
            return;
        }

        // 超时没拿到锁：后台开/关流水线（StartAcceleratingAsync/StopAcceleratingAsync）仍持
        // 信号量，它的 finally 里马上会 Release()。此刻 Dispose _opGate 会让那次 Release()
        // 抛 ObjectDisposedException，把后台任务打成 fault；连带的 _resolver.Dispose() 也可能
        // 撞上在途 DoH 查询。进程马上退出，这两个都是纯托管资源（无 OS 句柄泄漏风险），
        // 刻意不 Dispose——交给 OS 在进程退出时统一回收，避免退出路径自己崩。
    }
}
