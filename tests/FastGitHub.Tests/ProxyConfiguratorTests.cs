using System.IO;
using FastGitHub.Engine;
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

public sealed class GitProxyConfiguratorTests
{
    /// <summary>内存版 git config：记录每次调用，模拟"原本设了代理 / 原本没设"两种用户。</summary>
    private sealed class FakeGit : IGitRunner
    {
        public Dictionary<string, string> Values { get; }

        public List<string[]> Calls { get; } = new();

        public FakeGit(Dictionary<string, string>? values = null)
        {
            Values = values ?? new Dictionary<string, string>();
        }

        public (string Output, int ExitCode) Run(params string[] args)
        {
            Calls.Add(args);
            Assert.Equal("config", args[0]);
            Assert.Equal("--global", args[1]);

            // 形式：读 [config,--global,键] / 写 [config,--global,键,值] / 删 [config,--global,--unset,键]。
            if (args.Length == 4 && args[2] == "--unset")
            {
                Values.Remove(args[3]);
                return (string.Empty, 0);
            }

            if (args.Length == 4)
            {
                Values[args[2]] = args[3];
                return (string.Empty, 0);
            }

            // 读：原本没设时 git 退出码 1。
            return Values.TryGetValue(args[2], out string? value) ? (value, 0) : (string.Empty, 1);
        }
    }

    [Fact]
    public void Enable_points_both_protocols_at_local_port()
    {
        var git = new FakeGit();
        var configurator = new GitProxyConfigurator(git);

        configurator.Enable(18080);

        Assert.True(configurator.IsEnabled);
        Assert.Equal("http://127.0.0.1:18080", git.Values["http.proxy"]);
        Assert.Equal("http://127.0.0.1:18080", git.Values["https.proxy"]);
    }

    [Fact]
    public void Restore_returns_original_values_when_user_had_proxy()
    {
        var git = new FakeGit(new Dictionary<string, string>
        {
            ["http.proxy"] = "http://corp-proxy:3128",
            ["https.proxy"] = "http://corp-proxy:3128",
        });
        var configurator = new GitProxyConfigurator(git);
        configurator.Enable(18080);

        configurator.Restore();

        Assert.False(configurator.IsEnabled);
        Assert.Equal("http://corp-proxy:3128", git.Values["http.proxy"]);
        Assert.Equal("http://corp-proxy:3128", git.Values["https.proxy"]);
    }

    [Fact]
    public void Restore_unsets_when_user_had_no_proxy()
    {
        var git = new FakeGit();
        var configurator = new GitProxyConfigurator(git);
        configurator.Enable(18080);

        configurator.Restore();

        Assert.False(git.Values.ContainsKey("http.proxy"));
        Assert.False(git.Values.ContainsKey("https.proxy"));
    }

    [Fact]
    public void Restore_without_enable_is_a_no_op()
    {
        var git = new FakeGit();
        var configurator = new GitProxyConfigurator(git);

        configurator.Restore();

        Assert.Empty(git.Calls);
    }

    [Fact]
    public void RestoreFromBackup_writes_persisted_originals()
    {
        var git = new FakeGit();
        git.Values["http.proxy"] = "http://127.0.0.1:18080";
        git.Values["https.proxy"] = "http://127.0.0.1:18080";

        GitProxyConfigurator.RestoreFromBackup(git, "http://corp:3128", "");

        Assert.Equal("http://corp:3128", git.Values["http.proxy"]);
        Assert.False(git.Values.ContainsKey("https.proxy")); // 空串 = 原本没设，要 unset。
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
        var file = new ActiveStateFile(_path);
        var original = new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://old.pac");
        file.Write(18080, original, "http://corp:3128", "");

        ActiveState? state = file.TryRead();

        Assert.NotNull(state);
        Assert.Equal(18080, state!.Port);
        Assert.Equal(original, state.Proxy);
        Assert.Equal("http://corp:3128", state.GitHttp);
        Assert.Equal(string.Empty, state.GitHttps);

        file.Clear();
        Assert.Null(file.TryRead());
    }

    [Fact]
    public void RestoreProxy_gives_back_the_backup_when_we_still_own_the_autocfgurl()
    {
        var original = new SystemProxyState(0, "http://old-proxy:3128", "localhost", "http://old.pac");
        var file = new ActiveStateFile(_path);
        file.Write(18080, original, "", "");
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
        file.Write(18080, original, "", "");
        ActiveState state = file.TryRead()!;

        // 别的程序已经占上了自动代理脚本——绝不覆盖。
        var store = new FakeStore(new SystemProxyState(0, "", "", "http://clash.pac"));
        state.RestoreProxy(store);

        Assert.Equal("http://clash.pac", store.Current.AutoConfigUrl);
        Assert.Equal(0, store.NotifyCount);
    }
}
