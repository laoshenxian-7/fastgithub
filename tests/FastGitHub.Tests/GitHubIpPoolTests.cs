using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

/// <summary>
/// GitHubIpPool 质量排序逻辑的单元测试（不依赖真实网络）。
/// </summary>
public sealed class GitHubIpPoolTests
{
    [Fact]
    public void GetVerifiedCandidates_returns_only_recently_verified_ips_sorted_by_latency()
    {
        var pool = new GitHubIpPool();
        pool.ReportQuality("140.82.112.3", true, 800);   // 慢但可用
        pool.ReportQuality("20.205.243.166", true, 300); // 快
        pool.ReportQuality("192.30.255.112", true, 100); // 最快

        var verified = pool.GetVerifiedCandidates();
        // 按延迟升序：192.30.255.112(100) → 20.205.243.166(300) → 140.82.112.3(800)
        Assert.Equal(["192.30.255.112", "20.205.243.166", "140.82.112.3"], verified);
    }

    [Fact]
    public void GetVerifiedCandidates_excludes_failed_and_expired_entries()
    {
        var pool = new GitHubIpPool();
        pool.ReportQuality("140.82.112.3", true, 500);
        pool.ReportQuality("192.30.255.112", false, 0); // 探测失败：移除
        pool.ReportQuality("20.205.243.166", true, 400);

        var verified = pool.GetVerifiedCandidates();
        Assert.Equal(["20.205.243.166", "140.82.112.3"], verified);
        Assert.DoesNotContain("192.30.255.112", verified);
    }

    [Fact]
    public void GetCandidates_puts_verified_last_good_first_then_quality_order()
    {
        var pool = new GitHubIpPool();
        pool.MarkGood("20.205.243.166");
        // 只有体检确认过（有新鲜质量记录）的 _lastGood 才排第一。
        pool.ReportQuality("20.205.243.166", true, 100);
        pool.ReportQuality("140.82.112.3", true, 700);
        pool.ReportQuality("140.82.112.4", true, 900);

        var candidates = pool.GetCandidates();
        Assert.Equal("20.205.243.166", candidates[0]); // 体检确认过的上次成功排最前
        // 其余按质量：140.82.112.3(700) → 140.82.112.4(900) → 无数据的静态序
        var rest = candidates.Skip(1).ToList();
        Assert.Equal("140.82.112.3", rest[0]);
        Assert.Equal("140.82.112.4", rest[1]);
    }

    [Fact]
    public void GetCandidates_unverified_last_good_is_not_pinned_first()
    {
        var pool = new GitHubIpPool();
        // 只 MarkGood（TCP 连通）而无体检记录：不得钉在首位，否则 Pages CDN
        // 之类"握手能过但对 github.com 404"的地址会阻断自愈。
        pool.MarkGood("192.30.255.112");
        pool.ReportQuality("140.82.112.3", true, 500);

        var candidates = pool.GetCandidates();
        Assert.Equal("140.82.112.3", candidates[0]); // 按质量排序，lastGood 不插队
        // 回归 P2-5：无体检记录的 _lastGood 不再被剔出候选池（那会让它永不再被
        // 体检探测、无法自愈），而是留在正常排序里（无新鲜质量分即垫底）。
        Assert.Contains("192.30.255.112", candidates);
        Assert.NotEqual("192.30.255.112", candidates[0]); // 但不钉在首位
    }

    [Fact]
    public void GetCandidates_without_quality_data_keeps_static_order()
    {
        var pool = new GitHubIpPool();
        var candidates = pool.GetCandidates();
        // 无任何质量数据时保持静态候选顺序（GitHub 官方段顺序）。
        Assert.Equal("140.82.112.3", candidates[0]);
        Assert.Equal("140.82.112.4", candidates[1]);
    }

    [Fact]
    public void GetProbeTargets_rotates_so_every_ip_gets_probed()
    {
        var pool = new GitHubIpPool();
        var r0 = pool.GetProbeTargets(3, 0);
        var r1 = pool.GetProbeTargets(3, 1);
        var r2 = pool.GetProbeTargets(3, 2);

        // 三轮不重复（池有 12 个 IP，取 3 个轮转）。
        var all = new HashSet<string>(r0);
        all.UnionWith(r1);
        all.UnionWith(r2);
        Assert.Equal(9, all.Count);
    }

    /// <summary>
    /// 回归 P2-1（第四轮 stride 解耦引入）：忙时 LinkHealthChecker 传的是 count=BusyPerCycle=2。
    /// 若轮换步长与 count 脱钩（曾传 stride=_perCycle=3），start 只在 0/3/6/9 上打转，
    /// 窗口 {0,1}/{3,4}/{6,7}/{9,10} 让位置 2/5/8/11 成为永久黑窗——12 个候选里有 4 个
    /// 一次都探不到，整池 60/60 tick 都有过期项。这里按忙时实参连续跑 12 轮（两圈），
    /// 断言窗口首尾相接平铺、且 12 个静态候选全部被探到。
    /// </summary>
    [Fact]
    public void GetProbeTargets_busy_count_two_covers_all_candidates_within_six_rounds()
    {
        var pool = new GitHubIpPool();
        var all = pool.GetCandidates();
        const int busyPerCycle = 2; // 与 LinkHealthChecker.BusyPerCycle 一致。

        var probed = new HashSet<string>(StringComparer.Ordinal);
        const int rounds = 12; // 两整圈，覆盖"再往后也不会漏"的稳定性。
        for (int round = 0; round < rounds; round++)
        {
            var targets = pool.GetProbeTargets(busyPerCycle, round);

            // 本轮正好探 count 个。
            Assert.Equal(busyPerCycle, targets.Count);

            // 窗口必须与下一轮首尾相接（起点每轮前进 count），而不是固定步长跳着扫。
            for (int i = 0; i < busyPerCycle; i++)
            {
                Assert.Equal(all[(round * busyPerCycle + i) % all.Count], targets[i]);
            }

            probed.UnionWith(targets);
        }

        // 全覆盖：12 个静态候选一个不漏（前 6 轮即已铺满，后 6 轮重复同一顺序）。
        Assert.Equal(all.Count, probed.Count);
        Assert.All(all, ip => Assert.Contains(ip, probed));
    }

    /// <summary>空闲时 count=3 同样必须覆盖全池：12 个候选 4 轮探遍。</summary>
    [Fact]
    public void GetProbeTargets_idle_count_three_covers_all_candidates_within_four_rounds()
    {
        var pool = new GitHubIpPool();
        var all = pool.GetCandidates();

        var probed = new HashSet<string>(StringComparer.Ordinal);
        for (int round = 0; round < 4; round++)
        {
            probed.UnionWith(pool.GetProbeTargets(3, round));
        }

        Assert.Equal(all.Count, probed.Count);
        Assert.All(all, ip => Assert.Contains(ip, probed));
    }

    /// <summary>count 大于池容量时一轮探遍全池，不抛越界、不重复。</summary>
    [Fact]
    public void GetProbeTargets_count_larger_than_pool_takes_whole_pool_once()
    {
        var pool = new GitHubIpPool();
        var all = pool.GetCandidates();

        var targets = pool.GetProbeTargets(all.Count + 5, 3);

        Assert.Equal(all.Count, targets.Count);
        Assert.Equal(all.Count, targets.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// 按域名分池隔离：子域名的 lastGood/质量分不得污染主站（主站与子域 IP 段不同，
    /// 混池会把主站数据错派给子域）。MarkGood/ReportQuality 带域名时各池独立。
    /// 子域 lastGood relaxed 可用（动态 IP 无体检门槛）；其 verified 为空——
    /// CDN IP 不在静态官方 web 段里，主站静态池机制不覆盖子域（子域走 DNS/DoH 复用）。
    /// </summary>
    [Fact]
    public void Domain_pools_are_isolated_from_main_site()
    {
        var pool = new GitHubIpPool();

        // 子域名标记的 lastGood 与质量分，不应出现在主站池的 preferred/verified 里。
        pool.MarkGood("raw.githubusercontent.com", "185.199.108.133");
        pool.ReportQuality("raw.githubusercontent.com", "185.199.108.133", true, 100);

        // 主站：无质量数据时 preferred 为空、verified 为空，lastGood 不被钉在首位。
        Assert.Null(pool.GetPreferredIp("github.com"));
        Assert.Empty(pool.GetVerifiedCandidates("github.com"));

        // 子域名：relaxed preferred 有自己的数据；verified 为空（CDN IP 不在静态段）。
        Assert.Equal("185.199.108.133", pool.GetPreferredIp("raw.githubusercontent.com", requireVerified: false));
        Assert.Empty(pool.GetVerifiedCandidates("raw.githubusercontent.com"));

        // 主站 MarkGood/ReportQuality 不泄漏到子域名池的 verified（主站静态 IP
        // 也不在子域动态解析的意义里）。
        pool.MarkGood("github.com", "140.82.112.3");
        pool.ReportQuality("github.com", "140.82.112.3", true, 200);
        Assert.Equal("185.199.108.133", pool.GetPreferredIp("raw.githubusercontent.com", requireVerified: false)); // 子域仍是自己的 lastGood
        Assert.Equal("140.82.112.3", pool.GetPreferredIp("github.com"));
        Assert.DoesNotContain("140.82.112.3", pool.GetVerifiedCandidates("raw.githubusercontent.com"));
    }

    /// <summary>
    /// 体检目标按域名分层：主站静态段轮转探；子域名池只探 lastGood 动态地址——
    /// 候选列表借的主站静态段不提供子域服务（GET / 必 404），拿子域 SNI 探是白造流量。
    /// </summary>
    [Fact]
    public void Subdomain_probe_targets_only_include_lastGood_not_main_site_static_list()
    {
        var pool = new GitHubIpPool();

        // 子域名池无 lastGood：无可探目标，不拿主站静态段白探。
        Assert.Empty(pool.GetProbeTargets("raw.githubusercontent.com", 3, 0));

        // 有 lastGood：每轮只探这一个动态地址。
        pool.MarkGood("raw.githubusercontent.com", "185.199.108.133");
        Assert.Equal(["185.199.108.133"], pool.GetProbeTargets("raw.githubusercontent.com", 3, 0));

        // 主站：静态段轮转不变（3 个/轮，与既有行为一致）。
        var mainTargets = pool.GetProbeTargets("github.com", 3, 0);
        Assert.Equal(3, mainTargets.Count);
        Assert.Equal(3, mainTargets.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// GetKnownHosts 暴露已建池域名（体检器据此知道该探哪些池）；
    /// PoolFor 并发首访不竞态（多连接同时建同一子域池）。
    /// </summary>
    [Fact]
    public void GetKnownHosts_reflects_created_pools_and_concurrent_creation_is_safe()
    {
        var pool = new GitHubIpPool();
        Assert.Empty(pool.GetKnownHosts()); // 未访问任何域名时无池。

        pool.MarkGood("github.com", "140.82.112.3"); // 主站建池。
        _ = pool.GetCandidates("api.github.com");    // 子域首次访问建池。

        var hosts = pool.GetKnownHosts();
        Assert.Contains("github.com", hosts);
        Assert.Contains("api.github.com", hosts);

        // 并发建同一子域池不抛（Dictionary 并发写防护）。
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
            pool.ReportQuality("raw.githubusercontent.com", "185.199.108.133", true, 100)));
        Task.WaitAll(tasks.ToArray());
        Assert.Contains("raw.githubusercontent.com", pool.GetKnownHosts());
    }
}
