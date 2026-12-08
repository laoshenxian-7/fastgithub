using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace FastGitHub.Engine;

/// <summary>单个域名的两种访问方式对比结果；耗时为 null 表示没打通。</summary>
public sealed record HostProbeResult(string Host, bool DirectOk, int? DirectMs, bool ViaProxyOk, int? ViaProxyMs);

/// <summary>探测用的连接方式抽象：给定 host:port，尝试打通一次 TCP。</summary>
public interface ITunnelConnector
{
    Task<(bool Ok, int ElapsedMs)> ConnectAsync(string host, int port, CancellationToken ct);
}

/// <summary>直连：走系统 DNS 再直连。</summary>
public sealed class DirectConnector : ITunnelConnector
{
    private readonly TimeSpan _timeout;

    public DirectConnector(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(4);
    }

    public async Task<(bool Ok, int ElapsedMs)> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct);
            foreach (IPAddress address in addresses)
            {
                if (await TryConnectAsync(address, port, ct))
                {
                    elapsed.Stop();
                    return (true, (int)elapsed.ElapsedMilliseconds);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            elapsed.Stop();
        }

        return (false, (int)elapsed.ElapsedMilliseconds);
    }

    private async Task<bool> TryConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(_timeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address, port, linked.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>加速：先用 DoH 取真实地址，再与真实地址建立 TCP。</summary>
public sealed class AcceleratedConnector : ITunnelConnector
{
    private readonly IDnsLookup _dns;
    private readonly TimeSpan _timeout;

    public AcceleratedConnector(IDnsLookup dns, TimeSpan? timeout = null)
    {
        _dns = dns ?? throw new ArgumentNullException(nameof(dns));
        _timeout = timeout ?? TimeSpan.FromSeconds(4);
    }

    public async Task<(bool Ok, int ElapsedMs)> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        IReadOnlyList<string> ips;
        try
        {
            ips = await _dns.ResolveAsync(host, ct);
        }
        catch (Exception)
        {
            elapsed.Stop();
            return (false, (int)elapsed.ElapsedMilliseconds);
        }

        foreach (string ip in ips)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(_timeout);
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Parse(ip), port, linked.Token);
                elapsed.Stop();
                return (true, (int)elapsed.ElapsedMilliseconds);
            }
            catch (Exception)
            {
            }
        }

        elapsed.Stop();
        return (false, (int)elapsed.ElapsedMilliseconds);
    }
}

/// <summary>对比直连与加速两条路，给出每个 GitHub 域名的可达性与耗时。</summary>
public sealed class ConnectivityProbe
{
    public static readonly IReadOnlyList<string> TargetHosts =
    [
        "github.com",
        "raw.githubusercontent.com",
        "codeload.github.com",
        "api.github.com",
        "objects.githubusercontent.com",
    ];

    private readonly ITunnelConnector _direct;
    private readonly ITunnelConnector _accelerated;

    public ConnectivityProbe(ITunnelConnector direct, ITunnelConnector accelerated)
    {
        _direct = direct ?? throw new ArgumentNullException(nameof(direct));
        _accelerated = accelerated ?? throw new ArgumentNullException(nameof(accelerated));
    }

    public async Task<IReadOnlyList<HostProbeResult>> ProbeAllAsync(int port = 443, CancellationToken ct = default)
    {
        // 各域名并行探（每个域名内部直连/加速串行）：总耗时从“求和”降到“最慢一家”。
        List<Task<HostProbeResult>> tasks = TargetHosts
            .Select(host => Task.Run(async () =>
            {
                var (directOk, directMs) = await _direct.ConnectAsync(host, port, ct);
                var (viaProxyOk, viaProxyMs) = await _accelerated.ConnectAsync(host, port, ct);
                return new HostProbeResult(host, directOk, directOk ? directMs : null, viaProxyOk, viaProxyOk ? viaProxyMs : null);
            }, ct))
            .ToList();

        HostProbeResult[] results = await Task.WhenAll(tasks);
        return TargetHosts
            .Select((host, i) => results.First(r => r.Host == host))
            .ToList();
    }
}
