using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

public sealed class ConnectivityProbeTests
{
    private sealed class StubConnector : ITunnelConnector
    {
        public bool Ok { get; }
        public int Ms { get; }

        public StubConnector(bool ok, int ms) { Ok = ok; Ms = ms; }

        public Task<(bool Ok, int ElapsedMs)> ConnectAsync(string host, int port, CancellationToken ct)
            => Task.FromResult((Ok, Ms));
    }

    [Fact]
    public async Task Probe_reports_both_modes_per_host()
    {
        var probe = new ConnectivityProbe(new StubConnector(true, 120), new StubConnector(true, 45));

        var results = await probe.ProbeAllAsync();

        Assert.Equal(ConnectivityProbe.TargetHosts.Count, results.Count);
        var first = results[0];
        Assert.Equal("github.com", first.Host);
        Assert.True(first.DirectOk);
        Assert.Equal(120, first.DirectMs);
        Assert.True(first.ViaProxyOk);
        Assert.Equal(45, first.ViaProxyMs);
    }

    [Fact]
    public async Task Probe_marks_failed_mode_with_null_latency()
    {
        var probe = new ConnectivityProbe(new StubConnector(false, 3000), new StubConnector(true, 40));

        var results = await probe.ProbeAllAsync();

        var raw = results.Single(r => r.Host == "raw.githubusercontent.com");
        Assert.False(raw.DirectOk);
        Assert.Null(raw.DirectMs);
        Assert.True(raw.ViaProxyOk);
        Assert.Equal(40, raw.ViaProxyMs);
    }

    [Fact]
    public async Task Probe_covers_all_five_github_hosts()
    {
        var probe = new ConnectivityProbe(new StubConnector(true, 1), new StubConnector(true, 1));

        var results = await probe.ProbeAllAsync();

        Assert.Equal(
        [
            "github.com",
            "raw.githubusercontent.com",
            "codeload.github.com",
            "api.github.com",
            "objects.githubusercontent.com",
        ],
        results.Select(r => r.Host));    }
}
