using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

public sealed class LocalProxyTests : IAsyncLifetime
{
    private TcpListener? _target;
    private string? _targetIp;

    private sealed class FixedDns : IDnsLookup
    {
        public string[] Ips { get; }

        public FixedDns(params string[] ips) { Ips = ips; }

        public Task<IReadOnlyList<string>> ResolveAsync(string host, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(Ips);
    }

    public Task InitializeAsync()
    {
        _target = new TcpListener(IPAddress.Loopback, 0);
        _target.Start();
        _targetIp = ((IPEndPoint)_target.LocalEndpoint).Address.ToString();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _target?.Stop();
        return Task.CompletedTask;
    }
    /// <summary>CONNECT 隧道 + TLS 端到端：程序只透传字节，握手与内容都不被改动。</summary>
    [Fact]
    public async Task Connect_tunnel_passes_tls_untouched()
    {
        using var cert = TestCert.Create();
        using var target = _target!;
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        SslStream? serverSsl = null;
        TcpClient? serverClient = null;
        _ = Task.Run(async () =>
        {
            serverClient = await target.AcceptTcpClientAsync();
            serverSsl = new SslStream(serverClient.GetStream(), false, (_, _, _, _) => true);
            await serverSsl.AuthenticateAsServerAsync(cert, clientCertificateRequired: false, false);
        });

        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0, connectTimeout: TimeSpan.FromSeconds(4));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream proxyStream = client.GetStream();

        // 目标用 GitHub 域名（CONNECT 白名单只放行 GitHub 相关域名），端口指向本地测试监听。
        await proxyStream.WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT raw.githubusercontent.com:{targetPort} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"));
        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("200 Connection Established", head);

        using var clientSsl = new SslStream(proxyStream, false, (_, _, _, _) => true);
        await clientSsl.AuthenticateAsClientAsync("localhost");

        byte[] message = Encoding.UTF8.GetBytes("hello-via-proxy");
        await clientSsl.WriteAsync(message);
        await clientSsl.FlushAsync();
        byte[] received = new byte[message.Length];
        Assert.NotNull(serverSsl);
        await serverSsl!.ReadAsync(received);
        Assert.Equal(message, received);

        serverSsl.Dispose();
        serverClient?.Dispose();
    }

    [Fact]
    public async Task Connect_answers_504_when_all_dns_fails()
    {
        using var proxy = new LocalProxy(new FailingDns(), preferredPort: 0,
            connectTimeout: TimeSpan.FromSeconds(2), useIpPoolFallback: false);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT raw.githubusercontent.com:443 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("504", head);
    }

    [Fact]
    public async Task Connect_answers_504_when_no_upstream_address_reachable()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0, connectTimeout: TimeSpan.FromMilliseconds(300));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        // 目标必须是白名单内的 GitHub 域名，才会走到上游连接（并全部连不通）。
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT github.com:1 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("504", head);
    }

    /// <summary>回归 P3-10：CONNECT 只服务 GitHub 域名，本机进程不能把它当通用 TCP 中转。</summary>
    [Fact]
    public async Task Connect_to_non_github_host_is_rejected()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0,
            connectTimeout: TimeSpan.FromMilliseconds(300), useIpPoolFallback: false);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("403", head);
    }

    /// <summary>普通 HTTP 请求（非 CONNECT，绝对地址形式）也要能透传成原址请求。</summary>
    [Fact]
    public async Task Plain_http_request_is_forwarded_to_original_host()
    {
        using var target = _target!;
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        string? capturedRequestLine = null;
        string? capturedHost = null;
        _ = Task.Run(async () =>
        {
            using var accepted = await target.AcceptTcpClientAsync();
            using var reader = new StreamReader(accepted.GetStream(), Encoding.ASCII);
            capturedRequestLine = await reader.ReadLineAsync();
            capturedHost = await reader.ReadLineAsync();
            byte[] body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");
            await accepted.GetStream().WriteAsync(body);
        });

        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        // 回归 P3-7：普通 HTTP 也只放行 GitHub 域名，故用 GitHub 主机名（FixedDns 把它解析到本地测试监听）。
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET http://raw.githubusercontent.com:{targetPort}/path HTTP/1.1\r\nHost: raw.githubusercontent.com\r\nConnection: close\r\n\r\n"));

        using var reader = new StreamReader(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        Assert.Contains("200 OK", statusLine);
        string rest = await reader.ReadToEndAsync();
        Assert.Contains("\r\n\r\nok", rest);
    }

    /// <summary>回归 P3-7：普通 HTTP 请求非 GitHub 域名被 403 拒绝（不得当任意转发跳板）。</summary>
    [Fact]
    public async Task Plain_http_to_non_github_host_is_rejected()
    {
        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "GET http://example.com/path HTTP/1.1\r\nHost: example.com\r\nConnection: close\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("403", head);
    }

    /// <summary>
    /// 回归 P2-1：头与 body 同一段发出时，块状读会把 body 一并读进缓冲，
    /// 必须原样转发给上游，否则 POST body 被静默截断。
    /// </summary>
    [Fact]
    public async Task Plain_http_request_forwards_body_read_in_same_segment()
    {
        using var target = _target!;
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        // body 带尾随 \n，便于服务端用 ReadLineAsync 读到；Content-Length 与之一致。
        string body = "hello-world\n";
        _ = Task.Run(async () =>
        {
            using var accepted = await target.AcceptTcpClientAsync();
            using var reader = new StreamReader(accepted.GetStream(), Encoding.ASCII);
            _ = await reader.ReadLineAsync(); // 请求行
            while (true)
            {
                string? line = await reader.ReadLineAsync();
                if (line is null || line.Length == 0)
                {
                    break;
                }
            }

            string echoed = (await reader.ReadLineAsync())!;
            byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}");
            await accepted.GetStream().WriteAsync(resp);
        });

        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        // 头 + body 同一段发出，确保块状读把 body 一并读进缓冲。
        // 回归 P3-7：普通 HTTP 只放行 GitHub 域名，故用 GitHub 主机名。
        string request =
            $"POST http://raw.githubusercontent.com:{targetPort}/path HTTP/1.1\r\n" +
            $"Host: raw.githubusercontent.com\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "\r\n" +
            body;
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var reader = new StreamReader(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        Assert.Contains("200 OK", statusLine);
        while (true)
        {
            string? line = await reader.ReadLineAsync();
            if (line is null || line.Length == 0)
            {
                break;
            }
        }

        string echoed = await reader.ReadToEndAsync();
        Assert.Equal(body, echoed); // body 没被截断。
    }

    [Fact]
    public async Task Start_increments_port_when_preferred_is_occupied()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        int takenPort = ((IPEndPoint)occupied.LocalEndpoint).Port;

        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: takenPort);
        proxy.Start();

        Assert.True(proxy.Port > takenPort);
        using var probe = new TcpClient();
        await probe.ConnectAsync(IPAddress.Loopback, proxy.Port);
    }

    /// <summary>PAC 分流文件：系统代理只把 GitHub 域名引到本程序，其余直连。</summary>
    [Fact]
    public async Task Pac_file_advertises_local_proxy_port()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET http://127.0.0.1/proxy.pac HTTP/1.1\r\nHost: x\r\n\r\n"));

        byte[] buffer = new byte[2048];
        using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int read = await stream.ReadAsync(buffer, linked.Token);
        string body = Encoding.ASCII.GetString(buffer, 0, read);

        Assert.Contains("200 OK", body);
        // 带 DIRECT 兜底：代理挂掉时浏览器还能直连，不会整个 GitHub 失联。
        Assert.Contains($"PROXY 127.0.0.1:{proxy.Port}; DIRECT", body);
    }

    /// <summary>浏览器取 PAC 用的是普通路径形式（GET /proxy.pac），必须同样能下发。</summary>
    [Fact]
    public async Task Pac_file_served_for_origin_form_request()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /proxy.pac HTTP/1.1\r\nHost: x\r\n\r\n"));

        byte[] buffer = new byte[2048];
        using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int read = await stream.ReadAsync(buffer, linked.Token);
        string body = Encoding.ASCII.GetString(buffer, 0, read);

        Assert.Contains("200 OK", body);
        Assert.Contains($"PROXY 127.0.0.1:{proxy.Port}", body);
    }

    /// <summary>多协议 ProxyServer（Windows Internet 选项"高级"形态）取 https 段做兜底。</summary>
    [Fact]
    public void Fallback_proxy_prefers_https_segment_of_multi_protocol_server()
    {
        Assert.True(LocalProxy.TrySelectFallbackProxy(
            "http=10.0.0.1:8080;https=10.0.0.2:8443;socks=10.0.0.3:1080", out string host, out int port));
        Assert.Equal("10.0.0.2", host);
        Assert.Equal(8443, port);
    }

    /// <summary>多协议只有 http 段时退回 http 段。</summary>
    [Fact]
    public void Fallback_proxy_falls_back_to_http_segment_when_no_https()
    {
        Assert.True(LocalProxy.TrySelectFallbackProxy(
            "http=10.0.0.1:8080;socks=10.0.0.3:1080", out string host, out int port));
        Assert.Equal("10.0.0.1", host);
        Assert.Equal(8080, port);
    }

    /// <summary>简单 host:port 形式原样解析。</summary>
    [Fact]
    public void Fallback_proxy_parses_simple_host_port()
    {
        Assert.True(LocalProxy.TrySelectFallbackProxy("127.0.0.1:7897", out string host, out int port));
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(7897, port);
    }

    /// <summary>只有 socks 段（或解析不出 http/https）返回 false，让兜底安全回落 DIRECT。</summary>
    [Fact]
    public void Fallback_proxy_returns_false_for_socks_only()
    {
        Assert.False(LocalProxy.TrySelectFallbackProxy("socks=10.0.0.3:1080", out _, out _));
        Assert.False(LocalProxy.TrySelectFallbackProxy("garbage-no-port", out _, out _));
        Assert.False(LocalProxy.TrySelectFallbackProxy(null, out _, out _));
        Assert.False(LocalProxy.TrySelectFallbackProxy(string.Empty, out _, out _));
    }

    /// <summary>回归 P1：多协议 ProxyServer 曾被 LastIndexOf(':') 切出非法主机名、探测必失败回落 DIRECT。
    /// 现在取 https 段，端口有人监听时 PAC 兜底应输出该段而不是 DIRECT。</summary>
    [Fact]
    public async Task Pac_fallback_uses_https_segment_when_listening()
    {
        // 起一个真监听的"原代理"端口，三段都指它，验证 https 段被选中并写进 PAC。
        using var originProxy = new TcpListener(IPAddress.Loopback, 0);
        originProxy.Start();
        int originPort = ((IPEndPoint)originProxy.LocalEndpoint).Port;
        string multi = $"http=127.0.0.1:{originPort};https=127.0.0.1:{originPort};socks=127.0.0.1:{originPort}";

        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0)
        {
            OriginalProxyServer = multi,
        };
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /proxy.pac HTTP/1.1\r\nHost: x\r\n\r\n"));

        byte[] buffer = new byte[2048];
        using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int read = await stream.ReadAsync(buffer, linked.Token);
        string body = Encoding.ASCII.GetString(buffer, 0, read);

        Assert.Contains($"PROXY 127.0.0.1:{originPort}", body);
    }

    /// <summary>回归 P1：只有 socks 段时兜底必须安全回落 DIRECT（不得输出非法 PROXY 指令）。</summary>
    [Fact]
    public async Task Pac_fallback_is_direct_for_socks_only()
    {
        using var originProxy = new TcpListener(IPAddress.Loopback, 0);
        originProxy.Start();
        int originPort = ((IPEndPoint)originProxy.LocalEndpoint).Port;

        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0)
        {
            OriginalProxyServer = $"socks=127.0.0.1:{originPort}",
        };
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /proxy.pac HTTP/1.1\r\nHost: x\r\n\r\n"));

        byte[] buffer = new byte[2048];
        using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int read = await stream.ReadAsync(buffer, linked.Token);
        string body = Encoding.ASCII.GetString(buffer, 0, read);

        Assert.Contains("return \"DIRECT\"", body);
        Assert.DoesNotContain($"PROXY 127.0.0.1:{originPort}", body);
    }

    /// <summary>回归 P3-2：请求行前的前导空行（RFC 9112 允许）不再被当成断连。</summary>
    [Fact]
    public async Task Leading_blank_lines_before_request_line_are_skipped()
    {
        using var proxy = new LocalProxy(new FailingDns(), preferredPort: 0,
            connectTimeout: TimeSpan.FromSeconds(2), useIpPoolFallback: false);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        // 两个前导 CRLF 之后才是请求行；能走到上游连接（FixedDns 失败 → 504）就证明请求行被正确解析。
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "\r\n\r\nCONNECT raw.githubusercontent.com:443 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("504", head);
    }

    /// <summary>回归 P3-3：一条超长请求头在缓冲被多块填满后仍能正确判 431（先压缩回收已消费前缀再判）。</summary>
    [Fact]
    public async Task Long_single_header_still_reports_431()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();

        string bigHeader = new string('a', 40 * 1024);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET http://127.0.0.1/proxy.pac HTTP/1.1\r\nHost: x\r\nX-Big: {bigHeader}\r\n\r\n"));

        byte[] buffer = new byte[4096];
        string response;
        try
        {
            int read = await stream.ReadAsync(buffer);
            response = Encoding.ASCII.GetString(buffer, 0, read);
        }
        catch (IOException)
        {
            response = string.Empty; // 极端情况下服务端直接 RST，也算拒绝。
        }

        Assert.Contains("431", response);
    }

    /// <summary>每连接独立的请求头缓冲：并发多个连接互不串包（回归：共享 1 字节缓冲的竞争）。</summary>
    [Fact]
    public async Task Concurrent_requests_get_isolated_heads()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0);
        proxy.Start();

        int connections = 16;
        var tasks = new List<Task<string>>(connections);
        for (int i = 0; i < connections; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
                NetworkStream stream = client.GetStream();
                // 每个连接带自己的长请求头，确保缓冲内容不同。
                string marker = $"X-Marker-{index}-".PadRight(400, '=');
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET http://127.0.0.1/proxy.pac HTTP/1.1\r\nHost: x\r\n{marker}\r\n\r\n"));
                byte[] buffer = new byte[4096];
                using var linked = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                int read = await stream.ReadAsync(buffer, linked.Token);
                return Encoding.ASCII.GetString(buffer, 0, read);
            }));
        }

        string[] responses = await Task.WhenAll(tasks);
        foreach (string response in responses)
        {
            Assert.Contains("200 OK", response);
            Assert.Contains("FindProxyForURL", response);
        }
    }

    /// <summary>请求头超过 32KB 直接断开（防无界堆增长）。</summary>
    [Fact]
    public async Task Oversized_request_head_is_dropped()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0);
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();

        string bigHeader = new string('a', 40 * 1024);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET http://127.0.0.1/proxy.pac HTTP/1.1\r\nHost: x\r\nX-Big: {bigHeader}\r\n\r\n"));

        byte[] buffer = new byte[4096];
        string response;
        try
        {
            int read = await stream.ReadAsync(buffer);
            response = Encoding.ASCII.GetString(buffer, 0, read);
        }
        catch (IOException)
        {
            response = string.Empty; // 极端情况下服务端直接 RST，也算拒绝。
        }

        Assert.Contains("431", response); // 超 32KB 的请求头被拒。
    }

    /// <summary>CONNECT 一律用注入的 DNS（DoH）取真实地址，不做系统 DNS 直连探测</summary>
    [Fact]
    public async Task Connect_resolves_through_dns_lookup_only()
    {
        using var target = _target!;
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        TcpClient? serverClient = null;
        _ = Task.Run(async () => { serverClient = await target.AcceptTcpClientAsync(); });

        // host 用 GitHub 域名（满足 CONNECT 白名单），靠注入的 DNS（DoH）取真实地址，
        // 不碰系统 DNS——验证主链路始终走注入的解析器。
        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0, connectTimeout: TimeSpan.FromSeconds(4));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT raw.githubusercontent.com:{targetPort} HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("200 Connection Established", head);
        serverClient?.Dispose();
    }

    private static async Task<string> ReadResponseHeadAsync(TcpClient client)
    {
        // 不 dispose 流：调用方还要在同一连接上继续收发。
        var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        string head = (await reader.ReadLineAsync())!;
        var lines = new List<string> { head };
        while (true)
        {
            string? line = await reader.ReadLineAsync();
            if (line is null || line.Length == 0)
            {
                break;
            }
            lines.Add(line);
        }
        return string.Join(" | ", lines);
    }

    private sealed class FailingDns : IDnsLookup
    {
        public Task<IReadOnlyList<string>> ResolveAsync(string host, CancellationToken ct = default)
            => throw new InvalidOperationException("解析失败");
    }
}

/// <summary>自签名证书，只用于本地测试。</summary>
internal static class TestCert
{
    public static X509Certificate2 Create()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.DefaultKeySet);
    }
}
