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
        });
    }

    private void StartAcceleratingCore(int preferredPort)
    {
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
        StateChanged?.Invoke(this, EventArgs.Empty);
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
        StateChanged?.Invoke(this, EventArgs.Empty);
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
            StopAccelerating();
        }

        _opGate.Dispose();
        _resolver.Dispose();
    }
}
