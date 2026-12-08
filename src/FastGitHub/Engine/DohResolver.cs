using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace FastGitHub.Engine;

/// <summary>一个 DoH 服务端点用的查询方式。</summary>
public enum DohTransport
{
    /// <summary>POST /dns-query，body 为 application/dns-json。</summary>
    DnsJsonPost,

    /// <summary>GET /resolve?name=..&amp;type=A（AliDNS 不接受 dns-json 的 POST）。</summary>
    ResolveGet,
}

/// <summary>内置 DoH 端点：Name 用于日志，Host 用于 SNI 与证书校验。</summary>
public sealed record DohEndpoint(string Name, string Host, IReadOnlyList<string> IpAddresses, DohTransport Transport)
{
    public string Path => Transport == DohTransport.DnsJsonPost ? "/dns-query" : "/resolve";
}

/// <summary>一次实际请求的落点：要么走端点域名，要么按 IP 直连并强制 SNI/Host。</summary>
public sealed record DohTarget(DohEndpoint Endpoint, string Target, bool IsIpDirect);

/// <summary>全部内置端点都查不到真实地址时抛出。</summary>
public sealed class DohResolveException : Exception
{
    public DohResolveException(string host, string detail)
        : base($"暂时取不到 {host} 的真实地址：{detail}")
    {
    }
}

/// <summary>内置端点清单（初始顺序；运行中按结果自适应重排：成功前移、失败后移）。</summary>
public static class DohEndpoints
{
    public static readonly IReadOnlyList<DohEndpoint> BuiltIn =
    [
        // AliDNS 排第一：实测本机仅此端点通，避免先耗在不通端点上拖慢首次解析。
        new DohEndpoint("AliDNS", "dns.alidns.com", ["223.5.5.5", "223.6.6.6"], DohTransport.ResolveGet),
        new DohEndpoint("Cloudflare", "cloudflare-dns.com", ["1.1.1.1", "1.0.0.1"], DohTransport.DnsJsonPost),
        new DohEndpoint("Google", "dns.google", ["8.8.8.8", "8.8.4.4"], DohTransport.DnsJsonPost),
    ];
}

/// <summary>用 DNS over HTTPS 取域名的真实 IPv4 地址，带进程内缓存与端点失败冷却。</summary>
public sealed class DohResolver : IDnsLookup, IDisposable
{
    private const int MinCacheSeconds = 120;
    private const int MaxCacheSeconds = 3600;

    /// <summary>
    /// GitHub 官方经典 IPv4 段：实测本机 AliDNS 给 github.com 的答案（20.6.7.17）不可达，
    /// 而这些经典 IP 可达。DoH 答案连不通时由代理按序兜底尝试，仅对本程序加速的 GitHub 域名生效。
    /// </summary>
    private static readonly Dictionary<string, IReadOnlyList<string>> GitHubFallbackIps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["github.com"] = ["140.82.112.4", "140.82.113.4", "140.82.116.4"],
    };

    private readonly Func<DohTarget, HttpClient> _clientFactory;
    private readonly List<DohEndpoint> _endpoints; // 可变顺序，锁内读写。
    private readonly TimeSpan _failureCooldown;
    private const int MaxCacheEntries = 512;
    private readonly Dictionary<string, (IReadOnlyList<string> Ips, DateTime ExpiresUtc)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _failedUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<DohTarget, HttpClient> _clients = new();
    private readonly object _gate = new();

    public DohResolver(
        Func<DohTarget, HttpClient> clientFactory,
        IReadOnlyList<DohEndpoint>? endpoints = null,
        TimeSpan? failureCooldown = null)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _endpoints = new List<DohEndpoint>(endpoints ?? DohEndpoints.BuiltIn);
        _failureCooldown = failureCooldown ?? TimeSpan.FromMinutes(5);
    }

    public async Task<IReadOnlyList<string>> ResolveAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("域名不能为空", nameof(host));
        }

        string name = host.Trim().TrimEnd('.');

        lock (_gate)
        {
            if (_cache.TryGetValue(name, out var hit))
            {
                if (hit.ExpiresUtc > DateTime.UtcNow)
                {
                    return WithGitHubFallbacks(name, hit.Ips);
                }

                _cache.Remove(name); // 过期即清，避免浏览器加载大量域名时缓存无限增长
            }
        }

        var failures = new List<string>();
        IReadOnlyList<DohEndpoint> order;
        lock (_gate)
        {
            order = [.. _endpoints];
        }

        foreach (var endpoint in order)
        {
            if (IsFailed(endpoint.Name))
            {
                continue;
            }

            bool allTargetsFailed = false;
            foreach (var target in Targets(endpoint))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var http = GetOrCreateClient(target);
                    var (ips, ttlSeconds) = await QueryAsync(http, target, name).ConfigureAwait(false);
                    if (ips.Count > 0)
                    {
                        Cache(name, ips, ttlSeconds);
                        MoveToFront(endpoint.Name);
                        return WithGitHubFallbacks(name, ips);
                    }

                    failures.Add($"{endpoint.Name}/{target.Target} 没有返回 A 记录");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add($"{endpoint.Name}/{target.Target} {ex.Message}");
                    allTargetsFailed = true;
                }
            }

            if (allTargetsFailed)
            {
                MarkFailed(endpoint.Name);
                MoveToBack(endpoint.Name);
            }
        }

        throw new DohResolveException(name, string.Join("；", failures));
    }

    /// <summary>成功的端点前移、全失败的端点后移——下次解析优先试最近好使的。</summary>
    private void MoveToFront(string name)
    {
        lock (_gate)
        {
            Move(name, toFront: true);
        }
    }

    private void MoveToBack(string name)
    {
        lock (_gate)
        {
            Move(name, toFront: false);
        }
    }

    private void Move(string name, bool toFront)
    {
        int index = _endpoints.FindIndex(e => e.Name == name);
        if (index < 0)
        {
            return;
        }

        DohEndpoint endpoint = _endpoints[index];
        _endpoints.RemoveAt(index);
        _endpoints.Insert(toFront ? 0 : _endpoints.Count, endpoint);
    }

    private HttpClient GetOrCreateClient(DohTarget target)
    {
        // 缓存 HttpClient：SocketsHttpHandler 内部连接池可复用，避免每次查询都新建/销毁。
        lock (_gate)
        {
            if (_clients.TryGetValue(target, out var existing))
            {
                return existing;
            }

            var created = _clientFactory(target);
            _clients[target] = created;
            return created;
        }
    }

    private static IEnumerable<DohTarget> Targets(DohEndpoint endpoint)
    {
        yield return new DohTarget(endpoint, endpoint.Host, false);
        foreach (var ip in endpoint.IpAddresses)
        {
            yield return new DohTarget(endpoint, ip, true);
        }
    }

    private static async Task<(IReadOnlyList<string> Ips, int MinTtlSeconds)> QueryAsync(
        HttpClient http, DohTarget target, string name)
    {
        string url = target.Endpoint.Transport switch
        {
            DohTransport.DnsJsonPost => $"https://{target.Target}{target.Endpoint.Path}",
            _ => $"https://{target.Target}{target.Endpoint.Path}?name={Uri.EscapeDataString(name)}&type=A",
        };

        using var request = target.Endpoint.Transport switch
        {
            DohTransport.DnsJsonPost => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(
                    $$"""{"Questions":[{"name":"{{name}}","type":1}]}""",
                    Encoding.UTF8, "application/dns-json"),
            },
            _ => new HttpRequestMessage(HttpMethod.Get, url),
        };

        if (target.IsIpDirect)
        {
            request.Headers.Host = target.Endpoint.Host;
        }

        using var response = await http.SendAsync(request).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"解析服务返回 {(int)response.StatusCode}");
        }

        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("Answer", out var answer) || answer.ValueKind != JsonValueKind.Array)
        {
            return (Array.Empty<string>(), 0);
        }

        var ips = new List<string>();
        int minTtl = 0;
        foreach (var item in answer.EnumerateArray())
        {
            if (item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1
                && item.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
            {
                ips.Add(data.GetString()!);
                if (item.TryGetProperty("TTL", out var ttl) && ttl.ValueKind == JsonValueKind.Number)
                {
                    int t = ttl.GetInt32();
                    if (minTtl == 0 || t < minTtl)
                    {
                        minTtl = t;
                    }
                }
            }
        }

        return (ips, minTtl);
    }

    /// <summary>给 GitHub 域名附上经典 IP 兜底（去重），其余域名原样返回。</summary>
    private static IReadOnlyList<string> WithGitHubFallbacks(string host, IReadOnlyList<string> ips)
    {
        if (!GitHubFallbackIps.TryGetValue(host, out var fallbacks))
        {
            return ips;
        }

        var result = new List<string>(ips);
        var seen = new HashSet<string>(ips, StringComparer.OrdinalIgnoreCase);
        foreach (string ip in fallbacks)
        {
            if (seen.Add(ip))
            {
                result.Add(ip);
            }
        }

        return result;
    }

    private void Cache(string name, IReadOnlyList<string> ips, int ttlSeconds)
    {
        int seconds = Math.Clamp(ttlSeconds == 0 ? MinCacheSeconds : ttlSeconds, MinCacheSeconds, MaxCacheSeconds);
        lock (_gate)
        {
            // 封顶：仍满就整表清（宁可重查，不无限驻留）。
            if (_cache.Count >= MaxCacheEntries)
            {
                _cache.Clear();
            }

            _cache[name] = (ips, DateTime.UtcNow.AddSeconds(seconds));
        }
    }

    private bool IsFailed(string endpointName)
    {
        lock (_gate)
        {
            return _failedUntilUtc.TryGetValue(endpointName, out var until) && until > DateTime.UtcNow;
        }
    }

    private void MarkFailed(string endpointName)
    {
        lock (_gate)
        {
            _failedUntilUtc[endpointName] = DateTime.UtcNow + _failureCooldown;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var client in _clients.Values)
            {
                client.Dispose();
            }
            _clients.Clear();
        }
    }
}
