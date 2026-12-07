using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FastGitHub.Engine;

/// <summary>
/// 只监听 127.0.0.1 的本地代理：CONNECT 时先用 DoH 取真实地址，再与该地址建立 TCP 并双向透传字节，
/// TLS 握手与密钥全程原样通过，程序不解密、不注入证书。
/// </summary>
public sealed class LocalProxy : IDisposable
{
    private readonly IDnsLookup _dns;
    private readonly int _preferredPort;
    private readonly int _maxPortAttempts;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _idleTimeout;
    private readonly byte[] _oneByte = [0];

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private System.Threading.Timer? _trimTimer;

    /// <summary>当前活跃隧道数（Interlocked 维护）。</summary>
    private long _activeConnections;

    /// <summary>最近一次收到连接的时间（UTC ticks）。</summary>
    private long _lastActivityTicks;

    public LocalProxy(
        IDnsLookup dns,
        int preferredPort = 18080,
        int maxPortAttempts = 20,
        TimeSpan? connectTimeout = null,
        TimeSpan? idleTimeout = null)
    {
        _dns = dns ?? throw new ArgumentNullException(nameof(dns));
        _preferredPort = preferredPort;
        _maxPortAttempts = maxPortAttempts;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(4);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>实际监听端口（preferredPort 被占用时依次 +1）。</summary>
    public int Port { get; private set; }

    public bool IsRunning => _listener is not null;

    /// <summary>在 127.0.0.1 上开始监听并处理连接。</summary>
    public void Start()
    {
        Exception? last = null;
        for (int attempt = 0; attempt < _maxPortAttempts; attempt++)
        {
            int port = _preferredPort + attempt;
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        if (_listener is null)
        {
            throw new InvalidOperationException(
                $"在 {_preferredPort}~{_preferredPort + _maxPortAttempts - 1} 之间没有可用端口", last);
        }

        _acceptCts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_acceptCts.Token));

        // 空闲 60s 后把用过的内存还给系统，避免托盘程序长期占着工作集。
        _trimTimer = new System.Threading.Timer(MaybeTrim, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Stop()
    {
        Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct);
                Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(client, ct));
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        try
        {
            using var owned = client;
            // 与上游一致：接受侧也缩小内核收发缓冲，降低高并发时的内存占用。
            client.SendBufferSize = 16 * 1024;
            client.ReceiveBufferSize = 16 * 1024;
            var stream = client.GetStream();

        try
        {
            var (requestLine, headers) = await ReadRequestHeadAsync(stream, ct);
            if (requestLine is null)
            {
                return;
            }

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 3)
            {
                await WriteRawAsync(stream, "HTTP/1.1 400 Bad Request\r\n\r\n");
                return;
            }

            if (string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseHostPort(parts[1], out string host, out int port))
                {
                    await WriteRawAsync(stream, "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                await RelayAsync(stream, host, port, null, null, ct);
            }
            else
            {
                Uri? uri = Uri.TryCreate(parts[1], UriKind.Absolute, out Uri? absolute) ? absolute : null;
                // 浏览器取 PAC 时发的是普通路径形式（GET /proxy.pac），两种形式都要认。
                string path = uri?.AbsolutePath ?? parts[1];
                if (path.Equals("/proxy.pac", StringComparison.OrdinalIgnoreCase))
                {
                    await WritePacAsync(stream);
                    return;
                }

                if (uri is null || uri.Host.Length == 0)
                {
                    await WriteRawAsync(stream, "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                int port = uri.Port < 0 ? (uri.Scheme == "https" ? 443 : 80) : uri.Port;
                string originLine = $"{parts[0]} {uri.PathAndQuery} {parts[2]}";
                await RelayAsync(stream, uri.Host, port, headers, originLine, ct);
            }
        }
            catch (Exception)
            {
                // 客户端中途断开属于正常情况，连接对象由 using 释放。
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>
    /// 解析目标地址并打通隧道。headers 为 null 表示 CONNECT（只需回 200），
    /// 否则是普通 HTTP 请求（需要把绝对地址改成原址形式再转发）。
    /// 每个域名先记路径：直连可达就直连（保持原速），直连失败（被污染）才走 DoH 兜底。
    /// </summary>
    private async Task RelayAsync(
        NetworkStream clientStream,
        string host,
        int port,
        List<string>? headers,
        string? originRequestLine,
        CancellationToken ct)
    {
        var (useDoH, directClient, resolvedIps) = await DecidePathAsync(host, port, ct);

        TcpClient? upstream;
        if (useDoH)
        {
            IReadOnlyList<string> ips = resolvedIps ?? await ResolveForRelay(host, clientStream, ct);
            if (ips is null)
            {
                return;
            }

            upstream = await ConnectUpstreamAsync(ips, port, ct);
            if (upstream is null)
            {
                await WriteRawAsync(clientStream, "HTTP/1.1 504 Gateway Timeout\r\n\r\n");
                return;
            }
        }
        else if (directClient is not null)
        {
            upstream = directClient;
        }
        else
        {
            upstream = await ConnectDirectUpstreamAsync(host, port, ct);
            if (upstream is null)
            {
                await WriteRawAsync(clientStream, "HTTP/1.1 504 Gateway Timeout\r\n\r\n");
                return;
            }
        }

        using var _ = upstream;
        NetworkStream upstreamStream = upstream.GetStream();

        if (headers is null)
        {
            await WriteRawAsync(clientStream, "HTTP/1.1 200 Connection Established\r\n\r\n");
        }
        else
        {
            var builder = new StringBuilder(512);
            builder.Append(originRequestLine).Append("\r\n");
            foreach (string line in headers)
            {
                if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                builder.Append(line).Append("\r\n");
            }

            builder.Append($"Host: {host}{(port == 80 ? string.Empty : ":" + port)}").Append("\r\n\r\n");
            await WriteRawAsync(upstreamStream, builder.ToString());
        }

        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task toUpstream = PumpAsync(clientStream, upstreamStream, pumpCts.Token);
        Task toClient = PumpAsync(upstreamStream, clientStream, pumpCts.Token);
        await Task.WhenAny(toUpstream, toClient);
        pumpCts.Cancel();
        await Task.WhenAll(toUpstream, toClient);
    }

    /// <summary>每个域名的访问路径记忆：直连可达走直连（保持原速），直连失败才走 DoH；5 分钟刷新一次。</summary>
    private static readonly TimeSpan HostPathTtl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (bool UseDoH, DateTime ExpiresUtc)> _hostPath = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>决定这个域名走直连还是 DoH 兜底；首次访问时先探测直连（超时 1.5s，不干等）。</summary>
    private async Task<(bool UseDoH, TcpClient? DirectClient, IReadOnlyList<string>? ResolvedIps)> DecidePathAsync(string host, int port, CancellationToken ct)
    {
        if (_hostPath.TryGetValue(host, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
        {
            return (cached.UseDoH, null, null);
        }

        TcpClient? probe = await TryConnectDirectAsync(host, port, ct);
        if (probe is not null)
        {
            _hostPath[host] = (false, DateTime.UtcNow.Add(HostPathTtl));
            return (false, probe, null);
        }

        _hostPath[host] = (true, DateTime.UtcNow.Add(HostPathTtl));
        return (true, null, null);
    }

    /// <summary>竞速没拿到 DoH 答案时的兜底解析；失败回 502 并返回 null。</summary>
    private async Task<IReadOnlyList<string>?> ResolveForRelay(string host, NetworkStream clientStream, CancellationToken ct)
    {
        try
        {
            return await _dns.ResolveAsync(host, ct);
        }
        catch (Exception)
        {
            await WriteRawAsync(clientStream, "HTTP/1.1 502 Bad Gateway\r\n\r\n");
            return null;
        }
    }

    /// <summary>用系统 DNS 直连目标；成功返回已建立的连接，失败返回 null。</summary>
    private async Task<TcpClient?> TryConnectDirectAsync(string host, int port, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception)
        {
            return null;
        }

        foreach (IPAddress address in addresses)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(TimeSpan.FromSeconds(1.5));
                var tcp = NewTcpClient();
                await tcp.ConnectAsync(address, port, linked.Token);
                return tcp;
            }
            catch (Exception)
            {
                // 这个地址连不上，试下一个。
            }
        }

        return null;
    }

    /// <summary>缓存判定为直连可用后，每次请求重新直连（探测连接不能复用）。</summary>
    private async Task<TcpClient?> ConnectDirectUpstreamAsync(string host, int port, CancellationToken ct)
    {
        return await TryConnectDirectAsync(host, port, ct);
    }

    private static TcpClient NewTcpClient()
    {
        var tcp = new TcpClient();
        // GitHub 页面资源以小文件为主，16KB 收发缓冲足够；高并发时可省下每连接约 96KB 内核缓冲。
        tcp.SendBufferSize = 16 * 1024;
        tcp.ReceiveBufferSize = 16 * 1024;
        return tcp;
    }

    /// <summary>单向搬运；对端关闭或长时间无数据即返回。</summary>
    private async Task PumpAsync(Stream source, Stream sink, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(_idleTimeout);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(), idle.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    return; // 空闲超时
                }

                if (read <= 0)
                {
                    return;
                }

                await sink.WriteAsync(buffer.AsMemory(0, read), ct);
                await sink.FlushAsync(ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<TcpClient?> ConnectUpstreamAsync(IReadOnlyList<string> ips, int port, CancellationToken ct)
    {
        foreach (string ip in ips)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(_connectTimeout);
                var tcp = NewTcpClient();
                await tcp.ConnectAsync(IPAddress.Parse(ip), port, linked.Token);
                return tcp;
            }
            catch (Exception)
            {
                // 这个地址连不上，试下一个。
            }
        }

        return null;
    }

    private async Task<(string? RequestLine, List<string> Headers)> ReadRequestHeadAsync(
        NetworkStream stream, CancellationToken ct)
    {
        string? first = await ReadLineAsync(stream, ct);
        if (string.IsNullOrEmpty(first))
        {
            return (null, []);
        }

        var headers = new List<string>();
        while (true)
        {
            string? line = await ReadLineAsync(stream, ct);
            if (line is null)
            {
                return (null, []);
            }

            if (line.Length == 0)
            {
                break;
            }

            headers.Add(line);
        }

        return (first, headers);
    }

    private async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var builder = new StringBuilder(128);
        while (true)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(_idleTimeout);
            int read;
            try
            {
                read = await stream.ReadAsync(_oneByte.AsMemory(), linked.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (read == 0)
            {
                return null;
            }

            if (_oneByte[0] == '\n')
            {
                string line = builder.ToString();
                return line.EndsWith("\r") ? line[..^1] : line;
            }

            builder.Append((char)_oneByte[0]);
        }
    }

    /// <summary>系统代理用 PAC 分流：GitHub 相关域名走本程序加速，其余流量直连（不增加本程序负担）。</summary>
    private async Task WritePacAsync(NetworkStream stream)
    {
        string js = $$"""
function FindProxyForURL(url, host) {
  if (host == "github.com" || shExpMatch(host, "*.github.com") || shExpMatch(host, "*.githubusercontent.com")) {
    return "PROXY 127.0.0.1:{{Port}}";
  }
  return "DIRECT";
}
""";
        byte[] bytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nContent-Length: {js.Length}\r\nConnection: close\r\n\r\n{js}");
        await stream.WriteAsync(bytes.AsMemory());
        await stream.FlushAsync();
    }

    private static async Task WriteRawAsync(NetworkStream stream, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes.AsMemory());
        await stream.FlushAsync();
    }

    private static bool TryParseHostPort(string target, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        int colon = target.LastIndexOf(':');
        if (colon < 0)
        {
            return false;
        }

        host = target[..colon];
        return host.Length > 0 && int.TryParse(target[(colon + 1)..], out port) && port is > 0 and <= 65535;
    }

    /// <summary>空闲且无活跃隧道时，把 GC 堆与工作集还给系统。</summary>
    private void MaybeTrim(object? _)
    {
        if (Volatile.Read(ref _activeConnections) != 0)
        {
            return;
        }

        long last = Volatile.Read(ref _lastActivityTicks);
        if (last == 0 || DateTime.UtcNow.Ticks - last < TimeSpan.FromSeconds(60).Ticks)
        {
            return;
        }

        TrimWorkingSet();
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private static void TrimWorkingSet()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
    }

    public void Dispose()
    {
        _trimTimer?.Dispose();
        _trimTimer = null;
        _acceptCts?.Cancel();
        _listener?.Stop();
        _listener?.Dispose();
        _listener = null;
        _acceptCts?.Dispose();
        _acceptCts = null;
    }
}
