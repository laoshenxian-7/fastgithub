namespace FastGitHub.Engine;

/// <summary>
/// GitHub 官方 IP 段的候选池，用作 DNS/DoH 给出的地址全部连不通时的兜底。
/// 写死的是 GitHub 官方长期公布的 IP 段（不是一个会过期的具体 IP），
/// 段内主机位取 GitHub 实际分配的低位地址；连上的地址会被记住，下次优先复用。
/// 另维护一份"链路体检"质量分（带 github.com SNI 的实测延迟，10 分钟有效），
/// 让候选顺序跟随当前网络实况，而不是静态列表。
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
    /// 与体检节奏对齐——忙时（活跃≥2）每 30s 只探 2 个、12 个候选一轮 3 分钟，留足余量，
    /// 高峰期整池不会在探测一轮之前就整体过期。</summary>
    private static readonly TimeSpan QualityTtl = TimeSpan.FromMinutes(6);

    /// <summary>最近一次连通的地址（跨域名共享；GitHub 主站各域名 IP 段重叠）。</summary>
    private string? _lastGood;

    /// <summary>ip → (实测延迟 ms, 过期时刻)。只存体检成功的；失败的直接移除。</summary>
    private readonly Dictionary<string, QualityEntry> _quality = new();

    private readonly object _gate = new();

    private sealed record QualityEntry(double LatencyMs, DateTime ExpiresAt);

    /// <summary>
    /// 返回候选 IP：上次成功的排最前，其余按体检质量排序——
    /// 体检确认可用的（延迟升序）→ 无数据（静态序）→ 体检失败/过期的垫底。
    /// </summary>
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
            // 这样体检（GetProbeTargets 基于 GetCandidates）仍能重新探到它、有机会自愈，
            // 而不是像以前那样被彻底剔出候选池、永远无法恢复。
            list.AddRange(StaticCandidates
                .Where(ip => !(lastGoodPinned && string.Equals(ip, _lastGood, StringComparison.Ordinal)))
                .OrderBy(ip => ScoreOf(ip, now))
                .ThenBy(ip => Array.IndexOf(StaticCandidates, ip)));
            return list;
        }
    }

    /// <summary>
    /// 该 IP 是否有未过期的体检质量记录（体检确认过真的在提供 github.com 服务）。
    /// 供主站连接判断能否把一个"TCP 连通"的地址记为可用——只通 TCP 不算数，
    /// Pages CDN 之类握手能过但返回 404 的地址不能被钉成 _lastGood。
    /// </summary>
    public bool IsVerifiedFresh(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return false;
        }

        lock (_gate)
        {
            return IsVerifiedFreshLocked(ip, DateTime.UtcNow);
        }
    }

    private bool IsVerifiedFreshLocked(string ip, DateTime now)
    {
        return _quality.TryGetValue(ip, out var q) && q.ExpiresAt > now;
    }

    /// <summary>
    /// 只取"体检确认可用"的 IP（质量分未过期），按延迟升序。
    /// 供主站连接在系统 DNS 之前优先尝试——系统 DNS 常给出"能连但跑不动"的慢 IP。
    /// </summary>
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

    /// <summary>
    /// 取上次连通的地址，仅在它仍有未过期的体检记录时返回（否则 null）。
    /// 加新鲜度判断：过期的 _lastGood 可能已失效，主站连接若拿它串行先试一次会白等
    /// 一个连接超时（1s）。过期后交回给候选池排序/竞速处理。
    /// </summary>
    public string? GetPreferredIp()
    {
        lock (_gate)
        {
            return _lastGood is not null && IsVerifiedFreshLocked(_lastGood, DateTime.UtcNow)
                ? _lastGood
                : null;
        }
    }

    /// <summary>记录一个连通的地址，供后续连接优先复用。</summary>
    public void MarkGood(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return;
        }

        lock (_gate)
        {
            _lastGood = ip;
        }
    }

    /// <summary>
    /// 链路体检上报：ok=true 记录实测延迟（TTL 内有效，下次优先）；
    /// false 表示这个 IP 此刻不可用（握手失败），从可用集合里移除。
    /// </summary>
    public void ReportQuality(string ip, bool ok, double latencyMs)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return;
        }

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

    /// <summary>
    /// 取本轮体检目标：从候选头部轮转取 count 个（round 递增实现轮换），
    /// 不偏向列表头部。窗口长度恒等于起点步长（步长 = 本轮取几个），
    /// 所以相邻两轮的窗口首尾相接、严丝合缝平铺候选池：ceil(N/count) 轮必探遍全部 IP。
    /// 忙时 count 降到 2 也照样全覆盖——N=12 时 6 轮 × 30s = 3 分钟 &lt; 6 分钟质量分 TTL，
    /// 高峰期整池不会在轮完之前过期。不能把步长和 count 解耦：步长 3、窗口 2 时
    /// start 只在 0/3/6/9 上打转，位置 2/5/8/11 成为永久黑窗（每个周期漏探 1/3 候选）。
    /// </summary>
    /// <param name="count">本轮实际探测的 IP 数（同时也是轮换步长）。</param>
    /// <param name="round">轮换计数（每 tick 递增）。</param>
    public IReadOnlyList<string> GetProbeTargets(int count, int round)
    {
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
}
