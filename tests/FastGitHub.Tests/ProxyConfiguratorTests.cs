using FastGitHub.Engine;
using Xunit;

namespace FastGitHub.Tests;

public sealed class ProxyConfiguratorTests
{
    private sealed class FakeStore : ISystemProxyStore
    {
        public SystemProxyState Current { get; private set; } = new(0, "127.0.0.1:7897");

        public List<SystemProxyState> Writes { get; } = new();

        public List<SystemProxyState> Reads { get; } = new();

        public int NotifyCount { get; private set; }

        public SystemProxyState Read()
        {
            Reads.Add(Current);
            return Current;
        }

        public void Write(SystemProxyState state)
        {
            Writes.Add(state);
            Current = state;
        }

        public void NotifySettingsChanged() => NotifyCount++;
    }

    [Fact]
    public void Enable_saves_original_then_points_to_local_port()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);

        configurator.Enable(18080);

        Assert.True(configurator.IsEnabled);
        Assert.Equal(new SystemProxyState(1, "http://127.0.0.1:18080/proxy.pac"), store.Current);
        Assert.Equal(new SystemProxyState(0, "127.0.0.1:7897"), Assert.Single(store.Reads));
    }

    [Fact]
    public void Restore_writes_back_original_and_clears_state()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);
        configurator.Enable(18081);

        configurator.Restore();

        Assert.False(configurator.IsEnabled);
        Assert.Equal(new SystemProxyState(0, "127.0.0.1:7897"), store.Current);
        Assert.Equal(2, store.Writes.Count);
        Assert.Equal(new SystemProxyState(1, "http://127.0.0.1:18081/proxy.pac"), store.Writes[0]);
        Assert.Equal(new SystemProxyState(0, "127.0.0.1:7897"), store.Writes[1]);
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
    public void Enable_notifies_system_settings_change()
    {
        var store = new FakeStore();
        var configurator = new ProxyConfigurator(store);

        configurator.Enable(18080);

        Assert.Equal(1, store.NotifyCount);
    }
}
