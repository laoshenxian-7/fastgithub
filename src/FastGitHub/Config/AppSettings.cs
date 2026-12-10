using System.IO;
using System.Text.Json;

namespace FastGitHub.Config;

/// <summary>只保存用户真正会改的偏好。</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 18080;

    public bool LastEnabled { get; set; }
}

/// <summary>读写 exe 同目录 settings.json（旧版本在 %AppData%\FastGitHub\ 的自动兼容读取）。</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>程序数据目录：exe 同级（用户要求所有运行时文件集中在此）。</summary>
    public static string ProgramDirectory => AppContext.BaseDirectory;

    /// <summary>旧版本数据目录（%AppData%\FastGitHub\）：只用于兼容读取，不主动写入。</summary>
    public static string LegacyDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastGitHub");

    /// <summary>主路径：exe 同目录 settings.json；写失败（只读目录等极端情况）回退旧目录。</summary>
    public static string DefaultFilePath => Path.Combine(ProgramDirectory, "settings.json");

    /// <summary>兼容路径：旧版本 settings.json（迁移期读取用）。可注入——
    /// 默认指向 %AppData%，测试可指向临时目录隔离真实机器文件。</summary>
    public string LegacyFilePath { get; set; } = Path.Combine(LegacyDirectory, "settings.json");

    public AppSettings Load(string? path = null)
    {
        string file = path ?? DefaultFilePath;
        try
        {
            if (File.Exists(file))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Options)
                       ?? new AppSettings();
            }
        }
        catch (Exception)
        {
            // 主路径读不动（权限等）：继续试兼容路径。
        }

        // 兼容：主路径没有（或读不动）就读旧目录——迁移期用户升级后设置不丢。
        try
        {
            if (File.Exists(LegacyFilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(LegacyFilePath), Options)
                       ?? new AppSettings();
            }
        }
        catch (Exception)
        {
            // 旧路径也读不动：默认值。
        }

        return new AppSettings();
    }

    public void Save(AppSettings settings, string? path = null)
    {
        string file = path ?? DefaultFilePath;
        try
        {
            AtomicWrite(file, JsonSerializer.Serialize(settings, Options));
        }
        catch (Exception)
        {
            // exe 同目录不可写（装进 Program Files 之类）：回退旧目录，保证设置不丢。
            AtomicWrite(LegacyFilePath, JsonSerializer.Serialize(settings, Options));
        }
    }

    /// <summary>原子写入：先写临时文件再替换目标，避免中途被杀留下截断的 JSON。
    /// 写入/替换中途失败（磁盘满/被锁）时清掉截断的 .tmp 再上抛——与
    /// ActiveStateFile.AtomicWrite 行为一致，不留垃圾文件。</summary>
    private static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            if (File.Exists(path))
            {
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch (Exception)
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception)
            {
                // 删不掉就算了，原异常继续上抛。
            }

            throw;
        }
    }
}
