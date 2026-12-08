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
        pool.ReportQuality("185.199.108.153", true, 100); // 最快（但真实场景会被 HTTP 层排除）

        var verified = pool.GetVerifiedCandidates();
        // 按延迟升序：185.199.108.153(100) → 20.205.243.166(300) → 140.82.112.3(800)
        Assert.Equal(["185.199.108.153", "20.205.243.166", "140.82.112.3"], verified);
    }

    [Fact]
    public void GetVerifiedCandidates_excludes_failed_and_expired_entries()
    {
        var pool = new GitHubIpPool();
        pool.ReportQuality("140.82.112.3", true, 500);
        pool.ReportQuality("185.199.108.153", false, 0); // 探测失败：移除
        pool.ReportQuality("20.205.243.166", true, 400);

        var verified = pool.GetVerifiedCandidates();
        Assert.Equal(["20.205.243.166", "140.82.112.3"], verified);
        Assert.DoesNotContain("185.199.108.153", verified);
    }

    [Fact]
    public void GetCandidates_puts_last_good_first_then_quality_order()
    {
        var pool = new GitHubIpPool();
        pool.MarkGood("20.205.243.166");
        pool.ReportQuality("140.82.112.3", true, 700);
        pool.ReportQuality("185.199.109.153", true, 900);

        var candidates = pool.GetCandidates();
        Assert.Equal("20.205.243.166", candidates[0]); // 上次成功的永远第一
        // 其余按质量：140.82.112.3(700) → 185.199.109.153(900) → 无数据的静态序
        var rest = candidates.Skip(1).ToList();
        Assert.Equal("140.82.112.3", rest[0]);
        Assert.Equal("185.199.109.153", rest[1]);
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

        // 三轮不重复（池有 14 个 IP，取 3 个轮转）。
        var all = new HashSet<string>(r0);
        all.UnionWith(r1);
        all.UnionWith(r2);
        Assert.Equal(9, all.Count);
    }
}
