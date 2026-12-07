using System.Net.Http;

namespace FastGitHub.Engine;

/// <summary>
/// 生产用的 HTTP 客户端工厂：SNI 与证书校验始终指向端点服务域名，
/// 这样 https://1.1.1.1/dns-query 这种按 IP 直连的写法也能通过校验。
/// </summary>
public static class DohHttpClient
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static HttpClient CreateClient(DohTarget target)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = Timeout,
            UseCookies = false,
            // DoH 请求必须直连解析服务，绝不能走系统代理（加速开启时系统代理就是本程序自己）。
            UseProxy = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionLifetime = Timeout,
            SslOptions =
            {
                TargetHost = target.Endpoint.Host,
            },
        };

        return new HttpClient(handler) { Timeout = Timeout };
    }
}
