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
            var settings = new AppSettings { Port = 19099, LastEnabled = true };
            store.Save(settings, path);

            var loaded = store.Load(path);

            Assert.Equal(19099, loaded.Port);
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
        // LegacyFilePath 指向临时目录（隔离真实机器上的 %AppData% 旧文件）。
        var store = new SettingsStore
        {
            LegacyFilePath = Path.Combine(Path.GetTempPath(), $"legacy-missing-{Guid.NewGuid():N}.json"),
        };
        var loaded = store.Load(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json"));

        Assert.Equal(18080, loaded.Port);
        Assert.False(loaded.LastEnabled);
    }

    /// <summary>迁移兼容：主路径缺失时回退读旧版本（%AppData%）的 settings.json——
    /// 升级后旧设置不丢（用户改过的端口/上次开启状态延续）。</summary>
    [Fact]
    public void Load_falls_back_to_legacy_path_when_main_path_missing()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"fastgithub-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string legacy = Path.Combine(dir, "legacy-settings.json");
            new SettingsStore { LegacyFilePath = Path.Combine(dir, "unused.json") }
                .Save(new AppSettings { Port = 19555, LastEnabled = true }, legacy);

            var store = new SettingsStore { LegacyFilePath = legacy };
            var loaded = store.Load(Path.Combine(dir, "no-such.json"));

            Assert.Equal(19555, loaded.Port);
            Assert.True(loaded.LastEnabled);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
