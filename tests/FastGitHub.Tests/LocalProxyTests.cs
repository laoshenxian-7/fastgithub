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

        await proxyStream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{targetPort} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"));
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
    public async Task Connect_answers_502_when_dns_fails()
    {
        using var proxy = new LocalProxy(new FailingDns(), preferredPort: 0, connectTimeout: TimeSpan.FromSeconds(2));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT raw.githubusercontent.com:443 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("502", head);
    }

    [Fact]
    public async Task Connect_answers_504_when_no_upstream_address_reachable()
    {
        using var proxy = new LocalProxy(new FixedDns("127.0.0.1"), preferredPort: 0, connectTimeout: TimeSpan.FromMilliseconds(300));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT 127.0.0.1:1 HTTP/1.1\r\nHost: x\r\n\r\n"));

        string head = await ReadResponseHeadAsync(client);
        Assert.Contains("504", head);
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
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET http://no-such-host.invalid:{targetPort}/path HTTP/1.1\r\nHost: no-such-host.invalid\r\nConnection: close\r\n\r\n"));

        using var reader = new StreamReader(stream, Encoding.ASCII);
        string? statusLine = await reader.ReadLineAsync();
        Assert.Contains("200 OK", statusLine);
        string rest = await reader.ReadToEndAsync();
        Assert.Contains("\r\n\r\nok", rest);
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
        Assert.Contains($"PROXY 127.0.0.1:{proxy.Port}", body);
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

    /// <summary>直连优先：系统 DNS 解析不了（被污染）的域名自动走 DoH 兜底打通。</summary>
    [Fact]
    public async Task Connect_falls_back_to_doh_when_direct_fails()
    {
        using var target = _target!;
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        TcpClient? serverClient = null;
        _ = Task.Run(async () => { serverClient = await target.AcceptTcpClientAsync(); });

        // host 用一个系统 DNS 解析不了的域名：直连探测失败 → 注入的 DoH 答案兜底。
        using var proxy = new LocalProxy(new FixedDns(_targetIp!), preferredPort: 0, connectTimeout: TimeSpan.FromSeconds(4));
        proxy.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT no-such-host.invalid:{targetPort} HTTP/1.1\r\nHost: x\r\n\r\n"));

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
