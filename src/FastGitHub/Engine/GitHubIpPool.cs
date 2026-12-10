namespace FastGitHub.Engine;

/// <summary>
/// GitHub 官方 IP 段的候选池，用作 DNS/DoH 给出的地址全部连不通时的兜底。
/// 写死的是 GitHub 官方长期公布的 IP 段（不是一个会过期的具体 IP），
/// 段内主机位取 GitHub 实际分配的低位地址；连上的地址会被记住，下次优先复用。
/// 另维护一份"链路体检"质量分（带 github.com SNI 的实测延迟，6 分钟有效），
/// 让候选顺序跟随当前网络实况，而不是静态列表。
///
/// 按域名分池：GitHub 主站（github.com）与子域名（api./raw./*.githubusercontent.com）
/// 是不同 IP 段，混用一个池会把主站实测数据错派给子域名。池按域名键存，
/// 未分类的域名各自建池、首测后才有数据（本机常用域名就几个，开销可忽略）。
/// </summary>
public sealed class GitHubIpPool
{
    // GitHub 官方公布的 web IP 段（api.github.com/meta 的 web.hooks.git 段，IPv4）。
    // 主机位取实际分配常见的低位（.3/.4/.5 等），避免盲扫整段。
    private static readonly string[] StaticCandidates =
    [
        "140.82.112.3", "140.82.112.4", "140.82.113.3", "140.82.113.4",
        "140.82.114.3", "140.82.114.4", "140.82.116.3", "140.82.116.4",
        "20.205.243.166", "20.205.243.168",
        "192.30.255.112", "192.30.255.113",
    ];

    /// <summary>质量分有效期：网络实况几分钟一变，体检结果只信 6 分钟内的。
    /// 与体检节奏对齐——每域名池并行轮转探测（每轮 3 个、30s 一轮，4 轮探遍），
    /// 一轮 2 分钟，远小于过期窗口，坏窗口翻好时总是先有数据。</summary>
    private static readonly TimeSpan QualityTtl = TimeSpan.FromMinutes(6);

    /// <summary>域名池：主站与子域名分开，各自维护 lastGood/质量分。_poolGate 保护并发建池。</summary>
    private readonly Dictionary<string, DomainPool> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _poolGate = new();

    /// <summary>
    /// 取（或建）某域名的池。池对象方法均内部加锁，可安全并发；
    /// 字典本身由 _poolGate 保护（多个连接并发首访同一子域名时不竞态）。
    /// </summary>
    private DomainPool PoolFor(string host)
    {
        lock (_poolGate)
        {
            if (_pools.TryGetValue(host, out var pool))
            {
                return pool;
            }
            return _pools[host] = new DomainPool();
        }
    }

    /// <summary>
    /// 已建池的域名列表（主站 + 已被访问过的子域名）。供体检器得知"该探哪些池"——
    /// 否则体检器只认主站，子域池建了也永不被体检、永远无质量数据。
    /// </summary>
    public IReadOnlyList<string> GetKnownHosts()
    {
        lock (_poolGate)
        {
            return _pools.Keys.ToList();
        }
    }

    /// <summary>
    /// 返回候选 IP：上次成功的排最前，其余按体检质量排序——
    /// 体检确认可用的（延迟升序）→ 无数据（静态序）→ 体检失败/过期的垫底。
    /// </summary>
    public IReadOnlyList<string> GetCandidates(string host)
        => PoolFor(host).GetCandidates();

    /// <summary>
    /// 兼容入口：主站池（LocalProxy 无域名上下文的老调用点用）。
    /// </summary>
    public IReadOnlyList<string> GetCandidates()
        => GetCandidates("github.com");

    /// <summary>
    /// 该 IP 对某域名是否有未过期的体检质量记录（体检确认过真的在提供该域名服务）。
    /// 供连接判断能否把一个"TCP 连通"的地址记为可用——只通 TCP 不算数，
    /// Pages CDN 之类握手能过但返回 404 的地址不能被钉成可用。
    /// </summary>
    public bool IsVerifiedFresh(string host, string ip)
        => PoolFor(host).IsVerifiedFresh(ip);

    /// <summary>兼容入口：主站池。</summary>
    public bool IsVerifiedFresh(string ip)
        => IsVerifiedFresh("github.com", ip);

    /// <summary>
    /// 只取"体检确认可用"的 IP（质量分未过期），按延迟升序。
    /// 供连接在系统 DNS 之前优先尝试——系统 DNS 常给出"能连但跑不动"的慢 IP。
    /// </summary>
    public IReadOnlyList<string> GetVerifiedCandidates(string host)
        => PoolFor(host).GetVerifiedCandidates();

    /// <summary>兼容入口：主站池。</summary>
    public IReadOnlyList<string> GetVerifiedCandidates()
        => GetVerifiedCandidates("github.com");

    /// <summary>
    /// 取某域名上次连通的地址，仅在它仍有未过期的体检记录时返回（否则 null）。
    /// 加新鲜度判断：过期的可用地址可能已失效，主站连接若拿它串行先试一次会白等
    /// 一个连接超时（1s）。过期后交回给候选池排序/竞速处理。
    /// </summary>
    public string? GetPreferredIp(string host, bool requireVerified = true)
        => PoolFor(host).GetPreferredIp(requireVerified);

    /// <summary>记录某域名一个连通的地址，供后续连接优先复用。</summary>
    public void MarkGood(string host, string ip)
        => PoolFor(host).MarkGood(ip);

    /// <summary>兼容入口：主站池。</summary>
    public void MarkGood(string ip)
        => MarkGood("github.com", ip);

    /// <summary>
    /// 链路体检上报：ok=true 记录实测延迟（TTL 内有效，下次优先）；
    /// false 表示这个 IP 对某域名此刻不可用（握手失败），从可用集合里移除。
    /// </summary>
    public void ReportQuality(string host, string ip, bool ok, double latencyMs)
        => PoolFor(host).ReportQuality(ip, ok, latencyMs);

    /// <summary>兼容入口：主站池。</summary>
    public void ReportQuality(string ip, bool ok, double latencyMs)
        => ReportQuality("github.com", ip, ok, latencyMs);

    /// <summary>
    /// 取某域名本轮体检目标：从候选头部轮转取 count 个（round 递增实现轮换），
    /// 不偏向列表头部。窗口长度恒等于起点步长（步长 = 本轮取几个），
    /// 所以相邻两轮的窗口首尾相接、严丝合缝平铺候选池：ceil(N/count) 轮必探遍全部 IP。
    /// 忙时 count 降到 2 也照样全覆盖——N=12 时 6 轮 × 30s = 3 分钟 &lt; 6 分钟质量分 TTL，
    /// 高峰期整池不会在轮完之前过期。
    /// 主站之外的域名（子域名）只探 lastGood 一个动态地址：它们的候选列表借的是
    /// 主站静态段，那些 IP 不提供子域服务（GET / 必 404），拿子域 SNI 探是注定失败
    /// 的白造流量。
    /// </summary>
    public IReadOnlyList<string> GetProbeTargets(string host, int count, int round)
        => PoolFor(host).GetProbeTargets(
            string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase),
            count, round);

    /// <summary>兼容入口：主站池。</summary>
    public IReadOnlyList<string> GetProbeTargets(int count, int round)
        => GetProbeTargets("github.com", count, round);

    /// <summary>每个域名一份的池数据（lastGood + 质量分），锁内读写。</summary>
    private sealed class DomainPool
    {
        private readonly object _gate = new();
        private string? _lastGood;
        private readonly Dictionary<string, QualityEntry> _quality = new(StringComparer.Ordinal);

        private sealed record QualityEntry(double LatencyMs, DateTime ExpiresAt);

        public IReadOnlyList<string> GetCandidates()
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var list = new List<string>(StaticCandidates.Length + 1);
                // 只有 _lastGood 有未过期的体检记录时才信任它、排到队首；
                // 否则它可能只是"TCP 连得上"的地址（Pages CDN 之类握手能过但对
                // github.com 返回 404），钉在首位会阻断自愈，交给质量分正常排序。
                bool lastGoodPinned = _lastGood is not null && IsVerifiedFreshLocked(_lastGood, now);
                if (lastGoodPinned)
                {
                    list.Add(_lastGood!);
                }

                // 仅当 _lastGood 已被钉在队首时才从下方排序里排除它（避免重复）；
                // 过期/未验证的 _lastGood 不再被剔除——它留在正常排序里、因质量分过期自然垫底，
                // 这样体检（GetProbeTargets 基于 GetCandidates）仍能重新探到它、有机会自愈。
                list.AddRange(StaticCandidates
                    .Where(ip => !(lastGoodPinned && string.Equals(ip, _lastGood, StringComparison.Ordinal)))
                    .OrderBy(ip => ScoreOf(ip, now))
                    .ThenBy(ip => Array.IndexOf(StaticCandidates, ip)));
                return list;
            }
        }

        public bool IsVerifiedFresh(string ip)
        {
            lock (_gate)
            {
                return IsVerifiedFreshLocked(ip, DateTime.UtcNow);
            }
        }

        public IReadOnlyList<string> GetVerifiedCandidates()
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                // 钉在队首的 _lastGood 已由调用方单独优先尝试，这里剔除避免对同一 IP 重复试
                //（白等一个连接超时）。未验证/过期的 _lastGood 不剔除——它本就不在此列表里。
                bool lastGoodPinned = _lastGood is not null && IsVerifiedFreshLocked(_lastGood, now);
                return StaticCandidates
                    .Where(ip =>
                    {
                        if (lastGoodPinned && string.Equals(ip, _lastGood, StringComparison.Ordinal))
                        {
                            return false;
                        }

                        if (_quality.TryGetValue(ip, out var q))
                        {
                            return q.ExpiresAt > now;
                        }
                        return false;
                    })
                    .OrderBy(ip => _quality[ip].LatencyMs)
                    .ToList();
            }
        }

        public string? GetPreferredIp(bool requireVerified = true)
        {
            lock (_gate)
            {
                if (_lastGood is null)
                {
                    return null;
                }
                // relaxed（子域名用）：子域的 IP 来自 DoH/系统 DNS 动态解析、上次连通即记，
                // 没有体检门槛，几分钟内复用即可——DNS 答案短时间不会变。
                if (!requireVerified)
                {
                    return _lastGood;
                }
                return IsVerifiedFreshLocked(_lastGood, DateTime.UtcNow) ? _lastGood : null;
            }
        }

        public void MarkGood(string ip)
        {
            lock (_gate)
            {
                _lastGood = ip;
            }
        }

        public void ReportQuality(string ip, bool ok, double latencyMs)
        {
            lock (_gate)
            {
                if (ok)
                {
                    _quality[ip] = new QualityEntry(latencyMs, DateTime.UtcNow + QualityTtl);
                }
                else
                {
                    _quality.Remove(ip);
                }
            }
        }

        public IReadOnlyList<string> GetProbeTargets(bool isMainSite, int count, int round)
        {
            if (!isMainSite)
            {
                // 子域名池：候选列表借的是主站静态段，那些 IP 不提供子域服务——
                // 拿子域 SNI 探它们 GET / 必 404，注定失败还白造流量。真正值得复验的
                // 只有动态解析出来的 lastGood（它死了下次连接会重新 DoH 解析自愈）。
                lock (_gate)
                {
                    return _lastGood is null ? Array.Empty<string>() : [_lastGood];
                }
            }

            var all = GetCandidates();
            if (all.Count == 0)
            {
                return Array.Empty<string>();
            }

            // 探测数即步长：窗口 [start, start+take) 与下一轮起点连续，平铺整个池。
            // take 夹在 [1, N]：count > N 时一轮就探遍全池，此时步长取 N（轮换无意义但无害）。
            int take = Math.Clamp(count, 1, all.Count);
            int start = (int)((long)round * take % all.Count);
            var targets = new List<string>(take);
            for (int i = 0; i < take; i++)
            {
                targets.Add(all[(start + i) % all.Count]);
            }
            return targets;
        }

        private bool IsVerifiedFreshLocked(string ip, DateTime now)
            => _quality.TryGetValue(ip, out var q) && q.ExpiresAt > now;

        /// <summary>排序键：体检可用按延迟，无数据居中，体检失败/过期垫底。</summary>
        private int ScoreOf(string ip, DateTime now)
        {
            if (_quality.TryGetValue(ip, out var q))
            {
                if (q.ExpiresAt > now)
                {
                    return (int)q.LatencyMs; // 体检可用：按延迟升序
                }
                return 2_000_000; // 过期：垫底
            }
            return 1_000_000; // 无数据：居中
        }
    }
}