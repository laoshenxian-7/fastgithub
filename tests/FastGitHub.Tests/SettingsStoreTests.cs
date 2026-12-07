using FastGitHub.Config;
using Xunit;

namespace FastGitHub.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void Round_trips_user_preferences()
    {
        var store = new SettingsStore();
        string path = Path.Combine(Path.GetTempPath(), $"fastgithub-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new AppSettings { Port = 19099, RememberLastState = true, LastEnabled = true };
            store.Save(settings, path);

            var loaded = store.Load(path);

            Assert.Equal(19099, loaded.Port);
            Assert.True(loaded.RememberLastState);
            Assert.True(loaded.LastEnabled);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Load_returns_defaults_when_file_missing()
    {
        var store = new SettingsStore();
        var loaded = store.Load(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json"));

        Assert.Equal(18080, loaded.Port);
        Assert.False(loaded.RememberLastState);
        Assert.False(loaded.LastEnabled);
    }
}
