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
        _proxy = proxy;
        Port = proxy.Port;
        _configurator.Enable(proxy.Port);
        IsAccelerating = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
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
