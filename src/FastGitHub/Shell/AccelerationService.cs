using System;
using System.Net.Http;
using FastGitHub.Engine;

namespace FastGitHub.Shell;

/// <summary>把代理、系统代理设置和探测串起来，供托盘与主窗口使用。</summary>
public sealed class AccelerationService : IDisposable
{
    private readonly ProxyConfigurator _configurator;
    private readonly DohResolver _resolver;
    private LocalProxy? _proxy;

    public AccelerationService(ProxyConfigurator configurator)
    {
        _configurator = configurator;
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

        // 开启前自检：系统配置一旦写错就会让用户全网失联，所以先确认 PAC 真的能下发。
        if (!IsPacServable(proxy.Port))
        {
            proxy.Dispose();
            throw new InvalidOperationException("本机端口起来了，但分流脚本没能正常下发，已取消开启（网络设置保持原样）。");
        }

        _proxy = proxy;
        Port = proxy.Port;
        _configurator.Enable(proxy.Port);
        IsAccelerating = true;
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

    public void StopAccelerating()
    {
        _configurator.Restore();
        _proxy?.Dispose();
        _proxy = null;
        IsAccelerating = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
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
