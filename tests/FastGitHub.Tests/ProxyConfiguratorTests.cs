using System.IO;
using FastGitHub.Engine;
using FastGitHub.Shell;
using Xunit;

namespace FastGitHub.Tests;

public sealed class ProxyConfiguratorTests
{
    private static readonly SystemProxyState Original = new(0, "127.0.0.1:7897", "localhost; <local>", "http://old.pac");

    private sealed class FakeStore : ISystemProxyStore
    {
        public SystemProxyState Current { get; set; } = Original;

        public List<SystemProxyState> Writes { get; } = new();

        public int NotifyCount { get; private set; }

        public SystemProxyState Read() => Current;

        public void Write(SystemProxyState state)
        {
            Writes.Add(state);
            Current = state;
        }

        public void NotifySettingsChanged() => NotifyCount++;
    }

    [Fact]
    public void Enable_writes_pac_to_autocfgurl_and_leaves_server_untouched()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);

        configurator.Enable(18080);

        Assert.True(configurator.IsEnabled);
        // PAC 只进 AutoConfigUrl（自动代理脚本专用字段）；ProxyServer 原样保留。
        // 把 PAC URL 写进 ProxyServer 会被浏览器当代理地址解析，所有网页都打不开。
        Assert.Equal(new SystemProxyState(0, Original.Server, Original.Override, "http://127.0.0.1:18080/proxy.pac"), store.Current);
    }

    [Fact]
    public void Restore_writes_back_original_and_clears_state()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);
        configurator.Enable(18081);

        configurator.Restore();

        Assert.False(configurator.IsEnabled);
        Assert.Equal(Original, store.Current);
        Assert.Equal(2, store.Writes.Count);
        Assert.Equal(2, store.NotifyCount);
    }

    [Fact]
    public void Restore_without_prior_enable_is_a_no_op()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);

        configurator.Restore();

        Assert.Empty(store.Writes);
        Assert.Equal(0, store.NotifyCount);
    }

    [Fact]
    public void Restore_does_not_touch_registry_when_someone_else_changed_autocfgurl()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);
        configurator.Enable(18080);

        // 别的程序把自动代理脚本换成别家的了——必须不动注册表，只清自身状态。
        store.Current = new SystemProxyState(0, "127.0.0.1:7890", "x", "http://clash.pac");

        configurator.Restore();

        Assert.False(configurator.IsEnabled);
        Assert.Equal("http://clash.pac", store.Current.AutoConfigUrl);
        Assert.Single(store.Writes); // 只有 Enable 那次写。
    }

    [Fact]
    public void Enable_notifies_system_settings_change()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);

        configurator.Enable(18080);

        Assert.Equal(1, store.NotifyCount);
    }
}

/// <summary>
/// 回归 P2-6：开加速前用户的"实际出网方式"要分清 PAC / 手动代理 / 纯禁用三种，
/// 只取 Server 不看 ProxyEnable/AutoConfigUrl 会把 PAC 用户兜底钉成手动代理地址、
/// 把禁用用户兜底钉成残留死地址。
/// </summary>
public sealed class EffectiveOriginProxyTests
{
    [Fact]
    public void AutoConfigUrl_present_is_recorded_as_pac()
    {
        var state = new SystemProxyState(0, "127.0.0.1:7897", "x", "http://clash:9090/pac");
        Assert.Equal("pac=http://clash:9090/pac", AccelerationService.EffectiveOriginProxy(state));
    }

    [Fact]
    public void Enabled_manual_proxy_is_recorded_as_server()
    {
        var state = new SystemProxyState(1, "127.0.0.1:7897", "x", string.Empty);
        Assert.Equal("127.0.0.1:7897", AccelerationService.EffectiveOriginProxy(state));
    }

    [Fact]
    public void Fully_disabled_proxy_is_recorded_as_direct()
    {
        var state = new SystemProxyState(0, "127.0.0.1:7897", "x", string.Empty);
        Assert.Equal(string.Empty, AccelerationService.EffectiveOriginProxy(state));
    }

    [Fact]
    public void Disabled_with_stale_server_and_no_pac_is_direct()
    {
        // ProxyEnable=0 且 AutoConfigUrl 空：残留的 Server 是死地址，兜底必须 DIRECT。
        var state = new SystemProxyState(0, "10.0.0.1:8080", "x", string.Empty);
        Assert.Equal(string.Empty, AccelerationService.EffectiveOriginProxy(state));
    }
}

public sealed class ActiveStateFileTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public ActiveStateFileTests()
    {
        _dir = Directory.CreateTempSubdirectory("fastgithub-test-").FullName;
        _path = Path.Combine(_dir, "active.json");
    }

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class FakeStore : ISystemProxyStore
    {
        public SystemProxyState Current { get; private set; }

        public int NotifyCount { get; private set; }

        public FakeStore(SystemProxyState current) => Current = current;

        public SystemProxyState Read() => Current;

        public void Write(SystemProxyState state) => Current = state;

        public void NotifySettingsChanged() => NotifyCount++;
    }

    [Fact]
    public void Write_then_read_round_trips_the_restore_payload()
    {
        var file = new ActiveStateFile(_path) { LegacyPath = Path.Combine(_dir, "legacy-active.json") };
        var original = new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://old.pac");
        file.Write(18080, original);

        ActiveState? state = file.TryRead();

        Assert.NotNull(state);
        Assert.Equal(18080, state!.Port);
        Assert.Equal(original, state.Proxy);

        file.Clear();
        Assert.Null(file.TryRead());
    }

    /// <summary>迁移兼容：主路径缺失时回退读旧版本（%AppData%）的 active.json——
    /// 升级后进程在写新文件前崩溃，崩溃恢复仍能拿到还原载荷。</summary>
    [Fact]
    public void TryRead_falls_back_to_legacy_path_when_main_path_missing()
    {
        var legacy = Path.Combine(_dir, "legacy-active.json");
        var original = new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://old.pac");
        // 用一个 LegacyPath 指向别处的实例把载荷写进 legacy 文件（模拟旧版本留下的文件）。
        new ActiveStateFile(legacy) { LegacyPath = Path.Combine(_dir, "unused-legacy.json") }
            .Write(18081, original);

        var file = new ActiveStateFile(Path.Combine(_dir, "no-such.json"))
        {
            LegacyPath = legacy,
        };

        ActiveState? state = file.TryRead();
        Assert.NotNull(state);
        Assert.Equal(18081, state!.Port);
        Assert.Equal(original, state.Proxy);
    }

    [Fact]
    public void RestoreProxy_gives_back_the_backup_when_we_still_own_the_autocfgurl()
    {
        var original = new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://old.pac");
        var file = new ActiveStateFile(_path);
        file.Write(18080, original);
        ActiveState state = file.TryRead()!;

        var store = new FakeStore(new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://127.0.0.1:18080/proxy.pac"));
        state.RestoreProxy(store);

        Assert.Equal(original, store.Current);
        Assert.Equal(1, store.NotifyCount);
    }

    [Fact]
    public void RestoreProxy_leaves_alien_autocfgurl_untouched()
    {
        var original = new SystemProxyState(0, "http://old-proxy:3128", "", "");
        var file = new ActiveStateFile(_path);
        file.Write(18080, original);
        ActiveState state = file.TryRead()!;

        // 别的程序已经占上了自动代理脚本——绝不覆盖。
        var store = new FakeStore(new SystemProxyState(0, "", "", "http://clash.pac"));
        state.RestoreProxy(store);

        Assert.Equal("http://clash.pac", store.Current.AutoConfigUrl);
        Assert.Equal(0, store.NotifyCount);
    }
}
