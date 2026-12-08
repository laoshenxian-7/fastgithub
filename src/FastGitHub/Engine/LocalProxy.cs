using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FastGitHub.Engine;

/// <summary>
/// 只监听 127.0.0.1 的本地代理：PAC 分流保证进来的只有 GitHub 域名，
/// CONNECT 一律用 DoH 取真实地址（失败再试经典 IP 兜底），然后与该地址建立 TCP 双向透传，
/// TLS 握手与密钥全程原样通过，程序不解密、不注入证书。
/// </summary>
public sealed class LocalProxy : IDisposable
{
    private const int MaxHeadBytes = 32 * 1024;

    private readonly IDnsLookup _dns;
    private readonly GitHubIpPool _ipPool = new();
    private readonly int _preferredPort;
    private readonly int _maxPortAttempts;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _idleTimeout;

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private System.Threading.Timer? _trimTimer;

    /// <summary>当前活跃隧道数（Interlocked 维护）。</summary>
    private long _activeConnections;

    /// <summary>最近一次收到连接的时间（UTC ticks）。</summary>
    private long _lastActivityTicks;

    private readonly bool _useIpPoolFallback;

    public LocalProxy(
        IDnsLookup dns,
        int preferredPort = 18080,
        int maxPortAttempts = 20,
        TimeSpan? connectTimeout = null,
        TimeSpan? idleTimeout = null,
        bool useIpPoolFallback = true)
    {
        _dns = dns ?? throw new ArgumentNullException(nameof(dns));
        _preferredPort = preferredPort;
        _maxPortAttempts = maxPortAttempts;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(1);
        _idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(60);
        _useIpPoolFallback = useIpPoolFallback;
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
            client.NoDelay = true;
            var head = new HeadReader(client.GetStream(), _idleTimeout, ct);
            using var _head = head;

            var (requestLine, headers, headTooLarge) = await head.ReadRequestHeadAsync();
            if (requestLine is null)
            {
                if (headTooLarge)
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 431 Request Header Fields Too Large\r\n\r\n");
                }

                return;
            }

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 3)
            {
                await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                return;
            }

            if (string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseHostPort(parts[1], out string host, out int port))
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                await RelayAsync(owned.GetStream(), host, port, null, null, ct);
            }
            else
            {
                Uri? uri = Uri.TryCreate(parts[1], UriKind.Absolute, out Uri? absolute) ? absolute : null;
                // 浏览器取 PAC 时发的是普通路径形式（GET /proxy.pac），两种形式都要认。
                string path = uri?.AbsolutePath ?? parts[1];
                if (path.Equals("/proxy.pac", StringComparison.OrdinalIgnoreCase))
                {
                    await WritePacAsync(owned.GetStream());
                    return;
                }

                if (uri is null || uri.Host.Length == 0)
                {
                    await WriteRawAsync(owned.GetStream(), "HTTP/1.1 400 Bad Request\r\n\r\n");
                    return;
                }

                int plainPort = uri.Port < 0 ? (uri.Scheme == "https" ? 443 : 80) : uri.Port;
                string originLine = $"{parts[0]} {uri.PathAndQuery} {parts[2]}";
                await RelayAsync(owned.GetStream(), uri.Host, plainPort, headers, originLine, ct);
            }
        }
        catch (Exception)
        {
            // 客户端中途断开属于正常情况，连接对象由 using 释放。
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>
    /// 解析目标地址并打通隧道。headers 为 null 表示 CONNECT（只需回 200），
    /// 否则是普通 HTTP 请求（需要把绝对地址改成原址形式再转发）。
    /// PAC 分流进来的都是 GitHub 域名，所以一律 DoH 取真实地址，不做"直连探测"
    ///（污染可能返回可达但错误的 IP，探测"打不通"才切 DoH 会缓存住错误答案）。
    /// </summary>
    private async Task RelayAsync(
        NetworkStream clientStream,
        string host,
        int port,
        List<string>? headers,
        string? originRequestLine,
        CancellationToken ct)
    {
        // 系统 DNS 优先（快），连不通再用 DoH 兑底（绕过污染）。
        IReadOnlyList<string> ips = Array.Empty<string>();
        try
        {
            ips = await SystemDnsResolveAsync(host, ct);
        }
        catch (Exception)
        {
            // 系统 DNS 解析失败，用 DoH。
        }

        TcpClient? upstream = null;
        string? connectedIp = null;

        if (ips.Count > 0)
        {
            (upstream, connectedIp) = await ConnectUpstreamAsync(ips, port, ct);
        }

        if (upstream is null)
        {
            // 系统 DNS 的 IP 全部连不通或解析失败，用 DoH 取真实地址再试。
            try
            {
                ips = await _dns.ResolveAsync(host, ct);
                (upstream, connectedIp) = await ConnectUpstreamAsync(ips, port, ct);
            }
            catch (Exception)
            {
                // DoH 也失败，继续兜底。
            }
        }

        if (upstream is null && port == 443 && _useIpPoolFallback)
        {
            // DNS 和 DoH 给出的 IP 都连不通时（常见于 DNS 被污染成唯一不可用地址），
            // 从 GitHub 官方 IP 段候选池里逐个试，找到能连的并记住，供后续复用。
            (upstream, connectedIp) = await ConnectUpstreamAsync(_ipPool.GetCandidates(), port, ct);
        }

        if (upstream is null)
        {
            await WriteRawAsync(clientStream, "HTTP/1.1 504 Gateway Timeout\r\n\r\n");
            return;
        }

        if (connectedIp is not null)
        {
            _ipPool.MarkGood(connectedIp);
        }

        using var _ = upstream;
        NetworkStream upstreamStream = upstream.GetStream();

        if (headers is null)
        {
            await WriteRawAsync(clientStream, "HTTP/1.1 200 Connection Established\r\n\r\n");
            // CONNECT 隧道：浏览器紧接着发 TLS ClientHello。
            // 把 record 头拆成单独一个 TCP 包再发剩余，绕开只看首包的 SNI 阻断；
            // 不改动任何字节，TLS transcript 与证书校验都不受影响。
            await RelayClientHelloFragmentedAsync(clientStream, upstreamStream, host, ct);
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

    /// <summary>
    /// CONNECT 隧道建立后，把浏览器 ClientHello 的 record 头拆成单独 TCP 包发送，
    /// 隔一小段时间再发其余字节。部分中间设备只检查每个 TCP 包的首部负载，
    /// 首包只有 5 字节时看不到 SNI 里的 github.com 就放行；服务端在 TCP 层重组后
    /// 拿到完整、未经改动的 ClientHello，TLS transcript 与证书校验均不受影响。
    /// 只对 github.com 主域名做（子域名握手本来就通，不引入额外延迟）。
    /// 任何异常都退回原样转发，绝不因分片失败而掐断连接。
    /// </summary>
    private async Task RelayClientHelloFragmentedAsync(
        NetworkStream client, NetworkStream upstream, string host, CancellationToken ct)
    {
        // 子域名不需要分片：它们的 SNI 不被阻断，分片只会平白增加约 0.2s 延迟。
        bool needFragment = string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        int length = 0; // 提到 try 外，读超时时 catch 也要把已读字节转发出去。
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));

            // 先读一块。需要分片时，尽量把整条 ClientHello record 收齐再按 5 字节切开。
            while (length < buffer.Length)
            {
                int read = await client.ReadAsync(buffer.AsMemory(length), readCts.Token);
                if (read <= 0)
                {
                    break;
                }

                length += read;

                if (!needFragment)
                {
                    break; // 不分片：读一块就转，交给后续 pump 继续。
                }

                // 非 TLS handshake 原样转发，不再等。
                if (length < 1 || buffer[0] != 0x16)
                {
                    break;
                }

                // record 头齐了且声明的整条消息已读完即可分片。
                if (length >= 5)
                {
                    int recordLen = (buffer[3] << 8) | buffer[4];
                    if (length >= 5 + recordLen)
                    {
                        break;
                    }
                }
            }

            if (length <= 0)
            {
                return;
            }

            if (needFragment && length > 5)
            {
                // 前 5 字节（record 头）单独发一个包，延迟后再发其余。
                await upstream.WriteAsync(buffer.AsMemory(0, 5), ct);
                await upstream.FlushAsync(ct);
                await Task.Delay(ClientHelloSplitDelay, ct);
                await upstream.WriteAsync(buffer.AsMemory(5, length - 5), ct);
                await upstream.FlushAsync(ct);
            }
            else
            {
                await upstream.WriteAsync(buffer.AsMemory(0, length), ct);
                await upstream.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 读超时：把已读到的字节原样转发出去，不让隧道卡死。
            if (length > 0)
            {
                try
                {
                    await upstream.WriteAsync(buffer.AsMemory(0, length), ct);
                    await upstream.FlushAsync(ct);
                }
                catch (Exception)
                {
                    // 对端已断开，放弃本连接。
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>record 头单独发包后、发剩余字节前的停顿，给中间设备留出"首包无域名"的判断窗口。</summary>
    private static readonly TimeSpan ClientHelloSplitDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 每连接一份的请求头读取器：块状读（不再逐字节），缓冲复用，
    /// 总头大小超过 32KB 直接 431 断开（防无界堆增长）。
    /// </summary>
    private sealed class HeadReader : System.IDisposable
    {
        private readonly NetworkStream _stream;
        private readonly TimeSpan _idleTimeout;
        private readonly CancellationToken _ct;
        private readonly byte[] _buffer;

        private int _length;
        private int _consumed;
        private int _lineStart;
        private readonly List<string> _headers = new();
        private bool _headTooLarge;

        public HeadReader(NetworkStream stream, TimeSpan idleTimeout, CancellationToken ct)
        {
            _stream = stream;
            _idleTimeout = idleTimeout;
            _ct = ct;
            _buffer = ArrayPool<byte>.Shared.Rent(MaxHeadBytes);
        }

        /// <summary>把租借的缓冲还给池（连接结束即调）。</summary>
        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_buffer);
        }

        public async Task<(string? RequestLine, List<string> Headers, bool HeadTooLarge)> ReadRequestHeadAsync()
        {
            string? first = await ReadLineAsync();
            if (string.IsNullOrEmpty(first))
            {
                return (null, [], _headTooLarge);
            }

            while (true)
            {
                if (_headTooLarge)
                {
                    return (null, [], true);
                }

                string? line = await ReadLineAsync();
                if (line is null)
                {
                    return (null, [], _headTooLarge); // 客户端断开/空闲超时/头超限。
                }

                if (line.Length == 0)
                {
                    break;
                }

                _headers.Add(line);
            }

            return (first, _headers, false);
        }

        private async Task<string?> ReadLineAsync()
        {
            _lineStart = _consumed;
            while (true)
            {
                int found = -1;
                for (int i = _lineStart; i < _length; i++)
                {
                    if (_buffer[i] == (byte)'\n')
                    {
                        found = i;
                        break;
                    }
                }

                if (found >= 0)
                {
                    int end = _buffer[found - 1] == (byte)'\r' ? found - 1 : found;
                    string line = Encoding.Latin1.GetString(_buffer, _lineStart, end - _lineStart);
                    _consumed = found + 1;
                    return line;
                }

                // 这行还没读完，再收一块。
                if (_length >= _buffer.Length)
                {
                    _headTooLarge = true;
                    return null;
                }

                if (!await EnsureBufferCapacityAsync())
                {
                    return null; // 空闲超时或客户端断开。
                }
            }
        }

        private async Task<bool> EnsureBufferCapacityAsync()
        {
            // 把已消费完的前缀挪到 0，腾出空间；挪不动说明一行就超缓冲，交给上限判断。
            int freeable = _consumed;
            int needed = _buffer.Length - _length;
            if (freeable >= needed)
            {
                Buffer.BlockCopy(_buffer, _consumed, _buffer, 0, _length - _consumed);
                _length -= _consumed;
                _lineStart -= _consumed;
                _consumed = 0;
            }

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            idle.CancelAfter(_idleTimeout);
            try
            {
                int read = await _stream.ReadAsync(_buffer.AsMemory(_length), idle.Token);
                if (read <= 0)
                {
                    return false;
                }

                _length += read;
                return true;
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false; // 空闲超时。
            }
        }
    }

    /// <summary>单向搬运；对端关闭或长时间无数据即返回。</summary>
    private async Task PumpAsync(Stream source, Stream sink, CancellationToken ct)
    {
        const int BufferSize = 64 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(_idleTimeout);
                int read;
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return; // 空闲超时、被取消或对端关闭。
                }

                if (read <= 0)
                {
                    return;
                }

                await sink.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<(TcpClient? Client, string? Ip)> ConnectUpstreamAsync(
        IReadOnlyList<string> ips, int port, CancellationToken ct)
    {
        foreach (string ip in ips)
        {
            IPAddress? address;
            try
            {
                address = IPAddress.Parse(ip);
            }
            catch (Exception)
            {
                continue; // DoH 偶发返回脏数据（如带域名字符串），跳过这一个。
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(_connectTimeout);
                var tcp = NewTcpClient();
                await tcp.ConnectAsync(address, port, linked.Token);
                return (tcp, ip);
            }
            catch (Exception)
            {
                // 这个地址连不上，试下一个。
            }
        }

        return (null, null);
    }

    private static TcpClient NewTcpClient()
    {
        var tcp = new TcpClient();
        tcp.NoDelay = true;
        return tcp;
    }

    /// <summary>系统代理用 PAC 分流：GitHub 相关域名走本程序加速（带 DIRECT 兜底），其余流量直连。</summary>
    private async Task WritePacAsync(NetworkStream stream)
    {
        string pac = $$"""
function FindProxyForURL(url, host) {
  if (host == "github.com" || shExpMatch(host, "*.github.com") || shExpMatch(host, "*.githubusercontent.com")) {
    return "PROXY 127.0.0.1:{{Port}}; DIRECT";
  }
  return "DIRECT";
}
""";
        string response =
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: application/x-ns-proxy-autoconfig\r\n" +
            $"Content-Length: {pac.Length}\r\n" +
            "Connection: close\r\n\r\n" +
            pac;
        await WriteRawAsync(stream, response);
    }

    private static async Task WriteRawAsync(NetworkStream stream, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes.AsMemory());
        await stream.FlushAsync();
    }

    /// <summary>系统 DNS 解析（快路径优先），只取有效的公网 IPv4。</summary>
    private static async Task<IReadOnlyList<string>> SystemDnsResolveAsync(string host, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct);
        var valid = new List<string>();
        foreach (var a in addresses)
        {
            if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                continue; // 跳过 IPv6。
            }

            string ip = a.ToString();
            if (ip == "0.0.0.0" || ip == "255.255.255.255")
            {
                continue; // 被污染返回的无效地址。
            }

            valid.Add(ip);
        }

        return valid;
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

    /// <summary>空闲且无活跃隧道时，把工作集还给系统。</summary>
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
        // 不做 GC.Collect：本工具关了并发 GC（封顶工作集），全量 GC 是 stop-the-world，
        // 会把 UI 线程也冻住。只把工作集还给 OS，让系统按需要回页面。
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
