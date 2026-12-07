using System;
using System.Net.Http;
using FastGitHub.Engine;

namespace FastGitHub.Shell;

/// <summary>
/// 加速服务：只在本机起一个代理监听，绝不改系统代理设置——
/// 加速只作用于「用加速浏览器打开」的会话，其余上网行为完全不受影响。
/// </summary>
public sealed class AccelerationService : IDisposable
{
    private readonly DohResolver _resolver;
    private LocalProxy? _proxy;

    public AccelerationService()
    {
        _resolver = new DohResolver(DohHttpClient.CreateClient);
    }

    public bool IsAccelerating { get; private set; }

    /// <summary>本地代理实际占用的端口。</summary>
    public int Port { get; private set; }

    public event EventHandler? StateChanged;

    public void StartAccelerating(int preferredPort)
    {
        var proxy = new LocalProxy(_resolver, preferredPort);
        proxy.Start();

        // 开启前自检：本机端口必须能正常下发分流脚本，否则宁可不开。
        if (!IsPacServable(proxy.Port))
        {
            proxy.Dispose();
            throw new InvalidOperationException("本机端口起来了，但分流脚本没能正常下发，已取消开启。");
        }

        _proxy = proxy;
        Port = proxy.Port;
        IsAccelerating = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void StopAccelerating()
    {
        _proxy?.Dispose();
        _proxy = null;
        IsAccelerating = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>自检：从本机端口取一次分流脚本，必须拿到 200 和脚本内容。</summary>
    private static bool IsPacServable(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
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
