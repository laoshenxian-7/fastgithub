using System.Net;
using System.Net.Http;
using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

public sealed class DohResolverTests
{
    private sealed class FakeDohHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public List<HttpRequestMessage> Requests { get; } = new();

        public FakeDohHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }

    private static HttpClient NewClient(FakeDohHandler handler) => new(handler);

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/dns-json"),
        };
    }

    private static string RawAnswer => """{"Status":0,"Answer":[{"name":"raw.githubusercontent.com.","type":1,"TTL":300,"data":"185.199.108.133"},{"name":"raw.githubusercontent.com.","type":28,"TTL":300,"data":"2606:4700::1111"}]}""";

    [Fact]
    public async Task Resolve_picks_ipv4_records_and_ignores_ipv6()
    {
        var handler = new FakeDohHandler(_ => Json(RawAnswer));
        var resolver = new DohResolver(_ => NewClient(handler), failureCooldown: TimeSpan.FromMinutes(1));

        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");

        Assert.Equal(["185.199.108.133"], ips);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Resolve_reuses_cached_result_within_ttl()
    {
        var handler = new FakeDohHandler(_ => Json(RawAnswer));
        var resolver = new DohResolver(_ => NewClient(handler), failureCooldown: TimeSpan.FromMinutes(1));

        await resolver.ResolveAsync("raw.githubusercontent.com");
        await resolver.ResolveAsync("raw.githubusercontent.com");
        await resolver.ResolveAsync("RAW.GITHUBUSERCONTENT.COM");

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Resolve_falls_back_to_ip_direct_when_domain_target_fails()
    {
        var handler = new FakeDohHandler(request =>
        {
            if (request.RequestUri!.Host == "8.8.8.8")
            {
                return Json(RawAnswer);
            }

            throw new HttpRequestException("domain target blocked");
        });
        var endpoint = new DohEndpoint("Google", "dns.google", ["8.8.8.8"], DohTransport.DnsJsonPost);
        var resolver = new DohResolver(_ => NewClient(handler), [endpoint], failureCooldown: TimeSpan.FromMinutes(1));

        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");

        Assert.Equal(["185.199.108.133"], ips);
        var ipRequest = Assert.Single(handler.Requests, r => r.RequestUri!.Host == "8.8.8.8");
        Assert.Equal("dns.google", ipRequest.Headers.Host);
    }

    [Fact]
    public async Task Resolve_moves_to_next_endpoint_after_failure()
    {
        var handler = new FakeDohHandler(request =>
        {
            if (request.RequestUri!.Host is "cloudflare-dns.com" or "1.1.1.1" or "1.0.0.1")
            {
                throw new HttpRequestException("cloudflare blocked");
            }

            return Json(RawAnswer);
        });
        var endpoints = DohEndpoints.BuiltIn.Where(e => e.Name is "Cloudflare" or "AliDNS").ToArray();
        var resolver = new DohResolver(_ => NewClient(handler), endpoints, failureCooldown: TimeSpan.FromMinutes(1));

        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");

        Assert.Equal(["185.199.108.133"], ips);
        Assert.Contains(handler.Requests, r => r.RequestUri!.Host is "dns.alidns.com" or "223.5.5.5" or "223.6.6.6");
    }

    [Fact]
    public async Task Resolve_throws_when_every_endpoint_fails()
    {
        var handler = new FakeDohHandler(_ => throw new HttpRequestException("blocked"));
        var resolver = new DohResolver(_ => NewClient(handler), failureCooldown: TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("raw.githubusercontent.com"));

        Assert.Contains("raw.githubusercontent.com", ex.Message);
        Assert.Contains("Cloudflare", ex.Message);
    }

    [Fact]
    public async Task AliDNS_endpoint_uses_resolve_get_path()
    {
        var handler = new FakeDohHandler(_ => Json("""{"Status":0,"Answer":[{"name":"github.com.","type":1,"TTL":60,"data":"140.82.121.4"}]}"""));
        var endpoint = new DohEndpoint("AliDNS", "dns.alidns.com", ["223.5.5.5"], DohTransport.ResolveGet);
        var resolver = new DohResolver(_ => NewClient(handler), [endpoint], failureCooldown: TimeSpan.FromMinutes(1));

        var ips = await resolver.ResolveAsync("github.com");

        // DoH 答案在前，经典 IP 兜底在后（去重）。
        Assert.Equal(["140.82.121.4", "140.82.112.4", "140.82.113.4", "140.82.116.4"], ips);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/resolve", request.RequestUri!.AbsolutePath);
        Assert.Contains("name=github.com", request.RequestUri.Query);
    }

    [Fact]
    public async Task Empty_answer_is_not_cached_as_success()
    {
        var handler = new FakeDohHandler(_ => Json("""{"Status":0,"Answer":[]}"""));
        var resolver = new DohResolver(_ => NewClient(handler), failureCooldown: TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));

        Assert.Contains("github.com", ex.Message);
    }
}
