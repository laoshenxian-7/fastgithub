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

/// <summary>
/// 端点返回 Status==3（NXDOMAIN）：域名确实无记录。这是端点的合法应答，
/// 与传输/HTTP 故障不同——不应把端点计入失败、更不该冷却它。
/// </summary>
public sealed class DohNxDomainException : Exception
{
    public DohNxDomainException(string host)
        : base($"{host} 无 A 记录（NXDOMAIN）")
    {
    }
}

/// <summary>
/// 端点返回 Status==0 但 Answer 为空（NODATA）：域名存在但没有 A 记录。这是端点在线的
/// 合法应答，与传输/HTTP 故障不同——不应把端点计入失败、更不该冷却它。
/// </summary>
public sealed class DohNoDataException : Exception
{
    public DohNoDataException(string host)
        : base($"{host} 存在但无 A 记录（NODATA）")
    {
    }
}

/// <summary>内置端点清单（初始顺序；运行中按结果自适应重排：成功前移、失败后移）。</summary>
public static class DohEndpoints
{
    public static readonly IReadOnlyList<DohEndpoint> BuiltIn =
    [
        // 国内实测稳定的主端点。Cloudflare DoH（1.1.1.1/dns-query）在国内大部分地区
        // 被墙或严重丢包，作为兜底只会白等超时才切到 IP 池，已移除。
        new DohEndpoint("AliDNS", "dns.alidns.com", ["223.5.5.5", "223.6.6.6"], DohTransport.ResolveGet),
        // 第二端点：腾讯 DNSPod（doh.pub）。两个端点都查询、都失败才抛——
        // 单端点被间歇性干扰时另一半接住（此前单端点被冷却 5 分钟期间解析全断）。
        new DohEndpoint("DNSPod", "doh.pub", ["1.12.12.12", "120.53.53.53"], DohTransport.DnsJsonPost),
    ];
}

/// <summary>用 DNS over HTTPS 取域名的真实 IPv4 地址，带进程内缓存与端点失败冷却。</summary>
public sealed class DohResolver : IDnsLookup, IDisposable
{
    private const int MinCacheSeconds = 120;
    private const int MaxCacheSeconds = 3600;

    private readonly Func<DohTarget, HttpClient> _clientFactory;
    private readonly List<DohEndpoint> _endpoints; // 可变顺序，锁内读写。
    private readonly TimeSpan _failureCooldown;
    private const int MaxCacheEntries = 512;
    private readonly Dictionary<string, (IReadOnlyList<string> Ips, DateTime ExpiresUtc)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _failedUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<IReadOnlyList<string>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastFailureDetail = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>
    /// 按域名做单飞合并：同一域名并发解析时共享一次在途查询，
    /// 避免一次页面加载的 6-10 个连接各自发一遍相同的 DoH 请求。
    /// 任务完成（含异常）即从在途表移除；缓存仍只在成功时写入。
    /// </summary>
    public Task<IReadOnlyList<string>> ResolveAsync(string host, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("域名不能为空", nameof(host));
        }

        string name = host.Trim().TrimEnd('.');

        Task<IReadOnlyList<string>>? shared;
        lock (_gate)
        {
            if (_inFlight.TryGetValue(name, out shared))
            {
                return shared.WaitAsync(ct);
            }

            // 共享任务用 CancellationToken.None 创建：首个调用方的取消不该连累其它
            // 共享者（首个取消会让在途任务集体收取消）。各调用方统一用 WaitAsync(ct)
            // 施加自己的取消/超时——取消只让自己的等待结束，共享查询继续跑完（结果入缓存）。
            var task = ResolveCoreAsync(name, CancellationToken.None);
            _inFlight[name] = task;
            // 完成即摘除（成功/失败都摘），失败可重试、成功由缓存接管。
            task.ContinueWith(
                (_, key) => { lock (_gate) { _inFlight.Remove((string)key!); } },
                name,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task.WaitAsync(ct);
        }
    }

    private async Task<IReadOnlyList<string>> ResolveCoreAsync(string name, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(name, out var hit))
            {
                if (hit.ExpiresUtc > DateTime.UtcNow)
                {
                    return hit.Ips;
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

        // 内置端点只剩 AliDNS 一个：它一旦被冷却，若冷却期内一律跳过，子域解析会整体 504。
        // 记录本轮是否所有端点都在冷却——那样就对冷却最浅的端点做一次"半开"探测。
        // 端点列表为空（构造时传了空集合）时不进半开分支：没有候选可挑，挑 .First() 会抛。
        int coolingCount = order.Count(e => IsFailed(e.Name));
        bool allCooling = order.Count > 0 && coolingCount == order.Count;
        // 升序 = 剩余冷却最短者优先：它最可能已恢复，探测成功的收益最高（之前写成
        // OrderByDescending，取的是冷却最深的端点，与"挑冷却最浅"的意图正好相反）。
        DohEndpoint? halfOpen = allCooling
            ? order.OrderBy(e => CoolDownRemaining(e.Name)).First()
            : null;

        foreach (var endpoint in order)
        {
            bool isHalfOpenProbe = endpoint == halfOpen;
            if (IsFailed(endpoint.Name) && !isHalfOpenProbe)
            {
                continue;
            }

            bool coolDownEndpoint = false;
            bool endpointAnsweredLegitimately = false; // NXDOMAIN/NODATA：端点在线，只是无 A 记录。
            var endpointFailures = new List<string>();
            foreach (var target in Targets(endpoint))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var http = GetOrCreateClient(target);
                    var (ips, ttlSeconds) = await QueryAsync(http, target, name, ct).ConfigureAwait(false);
                    if (ips.Count > 0)
                    {
                        Cache(name, ips, ttlSeconds);
                        MoveToFront(endpoint.Name);
                        // 半开探测成功说明端点已恢复：立即解除冷却，后续解析回到正常路径。
                        if (isHalfOpenProbe)
                        {
                            ClearFailed(endpoint.Name);
                        }

                        return ips;
                    }

                    endpointFailures.Add($"{endpoint.Name}/{target.Target} 没有返回 A 记录");
                    coolDownEndpoint = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (DohNxDomainException ex)
                {
                    // Status==3（NXDOMAIN）是端点的合法应答——它在线且正常工作，
                    // 只是这个域名确实没有记录。记入失败详情，但不冷却该端点。
                    // 域名确实不存在，换本端点的其它 target（IP 直连）也是同样答案，直接下一个端点。
                    endpointFailures.Add($"{endpoint.Name}/{target.Target} {ex.Message}");
                    coolDownEndpoint = false;
                    endpointAnsweredLegitimately = true;
                    break;
                }
                catch (DohNoDataException ex)
                {
                    // Status==0 但 Answer 空（NODATA）同样是端点在线的合法应答——
                    // 域名存在、只是没有 A 记录。记入失败详情，但绝不 MarkFailed：
                    // 否则唯一端点被冷却 5 分钟，域名只是暂时没有 IPv4 就整体解析失败。
                    endpointFailures.Add($"{endpoint.Name}/{target.Target} {ex.Message}");
                    coolDownEndpoint = false;
                    endpointAnsweredLegitimately = true;
                }
                catch (Exception ex)
                {
                    endpointFailures.Add($"{endpoint.Name}/{target.Target} {ex.Message}");
                    coolDownEndpoint = true;
                }
            }

            failures.AddRange(endpointFailures);
            if (isHalfOpenProbe)
            {
                // 半开探测：拿到 A 记录即恢复（上面已 ClearFailed）；拿到合法无记录应答说明端点
                // 在线、只是这个域名没记录，同样解除冷却让后续解析走正常路径；只有真的又传输失败
                // 才重置冷却、下轮继续半开探测。
                if (!coolDownEndpoint || endpointAnsweredLegitimately)
                {
                    ClearFailed(endpoint.Name);
                }
                else
                {
                    MarkFailed(endpoint.Name);
                    RememberLastFailure(endpoint.Name, string.Join("；", endpointFailures));
                }
            }
            else if (coolDownEndpoint)
            {
                MarkFailed(endpoint.Name);
                MoveToBack(endpoint.Name);
                // 记下本次失败详情：冷却期内端点被跳过，回填它避免异常详情为空。
                RememberLastFailure(endpoint.Name, string.Join("；", endpointFailures));
            }
        }

        // 冷却期内所有端点被跳过、failures 为空时，回填上次失败详情，避免抛出空信息。
        string detail = failures.Count > 0
            ? string.Join("；", failures)
            : LastFailureDetail(order);
        throw new DohResolveException(name, detail);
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
        HttpClient http, DohTarget target, string name, CancellationToken ct)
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

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"解析服务返回 {(int)response.StatusCode}");
        }

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);

        // 先看应答 Status：3 = NXDOMAIN，是端点的"合法无记录"应答（域名确实不存在），
        // 不能和传输/HTTP 故障混为一谈——否则一次 NXDOMAIN 就把唯一端点冷却 5 分钟。
        int status = doc.RootElement.TryGetProperty("Status", out var statusProp)
            && statusProp.ValueKind == JsonValueKind.Number
            ? statusProp.GetInt32()
            : 0;
        if (status == 3)
        {
            throw new DohNxDomainException(name);
        }

        var ips = new List<string>();
        int minTtl = 0;
        if (doc.RootElement.TryGetProperty("Answer", out var answer) && answer.ValueKind == JsonValueKind.Array)
        {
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
        }

        if (ips.Count == 0)
        {
            // Status==0 且无 A 记录：合法 NODATA（域名存在但没有 IPv4 答案），端点在线且
            // 正常工作。绝不能当传输故障冷却端点（否则唯一端点被冷却 5 分钟）。非 0/非 3 的
            // 其它状态码属于服务端错误，仍走原路径（返回空 → 上层计失败）。
            if (status == 0)
            {
                throw new DohNoDataException(name);
            }

            return (Array.Empty<string>(), 0);
        }

        return (ips, minTtl);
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

    /// <summary>端点剩余冷却时长（未冷却返回零）。用于挑出"冷却最浅"的端点做半开探测。</summary>
    private TimeSpan CoolDownRemaining(string endpointName)
    {
        lock (_gate)
        {
            return _failedUntilUtc.TryGetValue(endpointName, out var until)
                ? until - DateTime.UtcNow
                : TimeSpan.Zero;
        }
    }

    /// <summary>解除端点冷却：半开探测确认端点恢复时调用，后续解析回到正常路径。</summary>
    private void ClearFailed(string endpointName)
    {
        lock (_gate)
        {
            _failedUntilUtc.Remove(endpointName);
        }
    }

    private void RememberLastFailure(string endpointName, string detail)
    {
        lock (_gate)
        {
            _lastFailureDetail[endpointName] = detail;
        }
    }

    private string LastFailureDetail(IReadOnlyList<DohEndpoint> order)
    {
        lock (_gate)
        {
            return string.Join("；", order
                .Where(e => _lastFailureDetail.TryGetValue(e.Name, out _))
                .Select(e => _lastFailureDetail[e.Name]));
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
