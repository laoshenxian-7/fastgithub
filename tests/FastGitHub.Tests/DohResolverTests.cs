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

    private static HttpClient NewClient(HttpMessageHandler handler) => new(handler);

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
        Assert.Contains("AliDNS", ex.Message);
    }

    [Fact]
    public async Task AliDNS_endpoint_uses_resolve_get_path()
    {
        var handler = new FakeDohHandler(_ => Json("""{"Status":0,"Answer":[{"name":"github.com.","type":1,"TTL":60,"data":"140.82.121.4"}]}"""));
        var endpoint = new DohEndpoint("AliDNS", "dns.alidns.com", ["223.5.5.5"], DohTransport.ResolveGet);
        var resolver = new DohResolver(_ => NewClient(handler), [endpoint], failureCooldown: TimeSpan.FromMinutes(1));

        var ips = await resolver.ResolveAsync("github.com");

        // DoH 答案直接返回，不再附加写死的兜底 IP。
        Assert.Equal(["140.82.121.4"], ips);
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

    /// <summary>回归 P2-5：唯一端点一次传输失败被冷却后，冷却期内仍要"半开"探测一次——
    /// 否则内置仅 AliDNS 时一次抖动就让后续子域解析全 504 达 5 分钟。恢复后应解除冷却。
    /// 显式注入单端点：测的是半开机制本身，内置端点清单增减不应改变本测试语义。</summary>
    [Fact]
    public async Task Cooldown_single_endpoint_still_half_open_probes_and_recovers()
    {
        // 第一次解析全程失败（域名 + 各 IP 直连都超时），之后端点恢复。
        var failFirst = new FailFirstHandler(3, () => Json(RawAnswer));
        var resolver = new DohResolver(
            _ => new HttpClient(failFirst),
            endpoints: [DohEndpoints.BuiltIn[0]],
            failureCooldown: TimeSpan.FromMinutes(5));

        // 第一次失败 → 端点进入冷却。
        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("raw.githubusercontent.com"));

        // 冷却期内第二次解析：唯一端点在冷却，必须仍做一次半开探测并成功解除冷却。
        // （若冷却期一律跳过，这里会抛 DohResolveException。）
        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");
        Assert.Equal(["185.199.108.133"], ips);

        // 解除冷却后走缓存，不再发请求。
        int afterRecovery = failFirst.RequestCount;
        await resolver.ResolveAsync("raw.githubusercontent.com");
        Assert.Equal(afterRecovery, failFirst.RequestCount);
    }

    /// <summary>双端点（当前内置 AliDNS + DNSPod）：两个端点都失败进入冷却后，冷却期内
    /// 半开探测最浅的端点、恢复即解除——单端点被间歇性干扰时另一半接住解析。</summary>
    [Fact]
    public async Task Cooldown_both_endpoints_half_open_probes_and_recovers()
    {
        // 两个端点都失败 → 都进冷却。budget 取两端点全部 target 数（3+3），
        // 否则一半失败额度被 AliDNS 用尽、DNSPod 首个 target 就直接成功测不到双冷却。
        var failFirst = new FailFirstHandler(6, () => Json(RawAnswer));
        var resolver = new DohResolver(_ => new HttpClient(failFirst), failureCooldown: TimeSpan.FromMinutes(5));

        // 两个端点都失败 → 都进冷却。
        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("raw.githubusercontent.com"));

        // 冷却期内仍做半开探测并成功：恢复后走缓存，不再发请求。
        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");
        Assert.Equal(["185.199.108.133"], ips);

        int afterRecovery = failFirst.RequestCount;
        await resolver.ResolveAsync("raw.githubusercontent.com");
        Assert.Equal(afterRecovery, failFirst.RequestCount);
    }

    /// <summary>半开探测仍失败时维持冷却：每次解析仍各探一次（不误报成功、也不永久放弃）。</summary>
    [Fact]
    public async Task Cooldown_single_endpoint_keeps_probing_while_still_failing()
    {
        var handler = new FakeDohHandler(_ => throw new HttpRequestException("still down"));
        var resolver = new DohResolver(_ => NewClient(handler), failureCooldown: TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));
        int afterFirst = handler.Requests.Count;
        Assert.True(afterFirst > 0);

        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));
        // 第二次解析在冷却期仍做了半开探测（又发了一批请求），而不是直接跳过。
        Assert.True(handler.Requests.Count > afterFirst);
    }

    /// <summary>半开探测拿到合法"无记录"应答（端点在线）也应解除冷却——下次解析回到正常路径。</summary>
    [Fact]
    public async Task Cooldown_single_endpoint_half_open_probe_sees_nodata_and_recovers()
    {
        // 第一次解析全程传输失败，之后端点一直返回合法 NODATA（Status=0、Answer 空）。
        var resolver = new DohResolver(
            _ => NewClient(new FailFirstHandler(3, () => Json("""{"Status":0,"Answer":[]}"""))),
            failureCooldown: TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));
        // 第二次：半开探测收到 NODATA → 端点在线、解除冷却；无 A 记录故仍抛，但冷却已清。
        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));
        // 第三次：端点已不在冷却，走正常路径（不再有冷却期跳过/半开的额外分支）。
        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));
    }

    /// <summary>回归 P3-1：所有端点都在冷却时，半开探测必须挑"剩余冷却最浅"的端点
    /// （最先失败、最可能已恢复的那个），而不是冷却最深者。</summary>
    [Fact]
    public async Task Half_open_probe_picks_shallowest_cooldown_endpoint()
    {
        // 第一轮：两个端点全失败，但 B 晚 50ms 才失败 → B 的冷却更深。
        var handler = new SkewedCascadeHandler(bDelay: TimeSpan.FromMilliseconds(50));
        var endpointA = new DohEndpoint("A", "a.example", ["10.0.0.1"], DohTransport.DnsJsonPost);
        var endpointB = new DohEndpoint("B", "b.example", ["10.0.0.2"], DohTransport.DnsJsonPost);
        var resolver = new DohResolver(
            _ => new HttpClient(handler),
            [endpointA, endpointB],
            failureCooldown: TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("raw.githubusercontent.com"));

        handler.Recovered = true; // 只有冷却最浅的 A 恢复，B 仍不可用。

        var ips = await resolver.ResolveAsync("raw.githubusercontent.com");

        // 挑中冷却最浅的 A：半开探测成功、解除冷却并返回答案。
        // 旧实现 OrderByDescending 会挑冷却最深的 B，B 再次失败 → 整体抛 DohResolveException。
        Assert.Equal(["185.199.108.133"], ips);
    }

    /// <summary>回归 P3-1：端点列表为空时不得在挑半开端点处抛 InvalidOperationException，
    /// 而应走正常的"解析失败"路径（DohResolveException）。</summary>
    [Fact]
    public async Task Empty_endpoint_list_fails_with_resolve_exception_not_invalid_operation()
    {
        var handler = new FakeDohHandler(_ => Json(RawAnswer));
        var resolver = new DohResolver(_ => NewClient(handler), [], failureCooldown: TimeSpan.FromMinutes(1));

        var ex = await Assert.ThrowsAsync<DohResolveException>(() => resolver.ResolveAsync("github.com"));

        Assert.Contains("github.com", ex.Message);
    }

    /// <summary>未恢复时所有目标都抛传输异常，但 b.example 的目标先等 bDelay ——
    /// 让两个端点的冷却截止时刻拉开确定差距，避免靠子毫秒时序决胜负。
    /// 恢复后只有 A 能应答，B 仍然失败。</summary>
    private sealed class SkewedCascadeHandler : HttpMessageHandler
    {
        private readonly TimeSpan _bDelay;

        public SkewedCascadeHandler(TimeSpan bDelay)
        {
            _bDelay = bDelay;
        }

        public bool Recovered { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool isB = request.RequestUri!.Host is "b.example" or "10.0.0.2";
            if (!Recovered)
            {
                if (isB)
                {
                    Thread.Sleep(_bDelay);
                }

                throw new HttpRequestException("endpoint down");
            }

            if (isB)
            {
                throw new HttpRequestException("B still down");
            }

            return Task.FromResult(Json(RawAnswer));
        }
    }

    /// <summary>前 budget 次请求抛传输异常，之后改返回固定应答——模拟端点"抖动后恢复"。</summary>
    private sealed class FailFirstHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage> _recover;
        private int _remaining;

        public FailFirstHandler(int budget, Func<HttpResponseMessage> recover)
        {
            _remaining = budget;
            _recover = recover;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (_remaining > 0)
            {
                _remaining--;
                throw new HttpRequestException("transient timeout");
            }

            return Task.FromResult(_recover());
        }
    }
}
