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
    private readonly IGitRunner _git;
    private readonly ISystemProxyStore _proxyStore;
    private readonly ActiveStateFile _activeStateFile;
    private readonly GitProxyConfigurator _gitProxy;
    private readonly ProxyConfigurator _systemProxy;
    private LocalProxy? _proxy;

    /// <summary>开/关操作互斥：连点不会双开端口、双写注册表。</summary>
    private int _opInProgress;

    public AccelerationService(
        ISystemProxyStore? proxyStore = null,
        IGitRunner? git = null,
        ActiveStateFile? activeStateFile = null)
    {
        _resolver = new DohResolver(DohHttpClient.CreateClient);
        _git = git ?? new SystemGitRunner();
        _proxyStore = proxyStore ?? new RegistryProxyStore();
        _activeStateFile = activeStateFile ?? new ActiveStateFile();
        _gitProxy = new GitProxyConfigurator(_git);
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
        GitProxyConfigurator.RestoreFromBackup(_git, stale.GitHttp, stale.GitHttps);
        _activeStateFile.Clear();
        return true;
    }

    public void StartAccelerating(int preferredPort)
    {
        StartAcceleratingCore(preferredPort);
    }

    /// <summary>后台跑整条开启流水线（git 进程、系统代理刷新都可能秒级），调用方 UI 线程不阻塞。</summary>
    public Task StartAcceleratingAsync(int preferredPort)
    {
        return Task.Run(() =>
        {
            if (Interlocked.Exchange(ref _opInProgress, 1) == 1)
            {
                return; // 上一次开关还没跑完，直接忽略。
            }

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
                Interlocked.Exchange(ref _opInProgress, 0);
            }
        });
    }

    public void StopAccelerating()
    {
        StopAcceleratingCore();
    }

    /// <summary>后台跑关闭流水线（git 还原 + 系统代理刷新）。</summary>
    public Task StopAcceleratingAsync()
    {
        return Task.Run(() =>
        {
            if (Interlocked.Exchange(ref _opInProgress, 1) == 1)
            {
                return;
            }

            try
            {
                StopAcceleratingCore();
            }
            finally
            {
                Interlocked.Exchange(ref _opInProgress, 0);
            }
        });
    }

    private void StartAcceleratingCore(int preferredPort)
    {
        var proxy = new LocalProxy(_resolver, preferredPort);
        proxy.Start();

        try
        {
            // 开启前自检：本机端口必须能正常下发分流脚本，否则宁可不开。
            if (!IsPacServable(proxy.Port))
            {
                throw new InvalidOperationException("本机端口起来了，但分流脚本没能正常下发，已取消开启。");
            }

            int port = proxy.Port;
            // 持久化还原载荷后再动注册表/git：进程中途崩了，下次启动也能还原。
            SystemProxyState original = _proxyStore.Read();
            string gitHttpBackup = ReadGitValue("http.proxy");
            string gitHttpsBackup = ReadGitValue("https.proxy");
            _activeStateFile.Write(port, original, gitHttpBackup, gitHttpsBackup);

            _systemProxy.Enable(port);
            _gitProxy.Enable(port);
        }
        catch (Exception)
        {
            // 写了一半就全数回退，绝不把网络设置留在半开状态。
            _activeStateFile.Clear();
            _gitProxy.Restore();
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

        _gitProxy.Restore();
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
            _gitProxy.Restore();
            _systemProxy.Restore();
            _activeStateFile.Clear();
        }
        catch (Exception)
        {
            // best effort：护栏里不能再抛。
        }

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

    private string ReadGitValue(string key)
    {
        var (output, exitCode) = _git.Run("config", "--global", key);
        return exitCode == 0 ? output : string.Empty;
    }

    public async Task<IReadOnlyList<HostProbeResult>> ProbeAsync()
    {
        var probe = new ConnectivityProbe(
            new DirectConnector(TimeSpan.FromSeconds(3)),
            new AcceleratedConnector(_resolver, TimeSpan.FromSeconds(3)));
        return await probe.ProbeAllAsync();
    }

    public void Dispose()
    {
        if (IsAccelerating)
        {
            StopAccelerating();
        }

        _resolver.Dispose();
    }
}
