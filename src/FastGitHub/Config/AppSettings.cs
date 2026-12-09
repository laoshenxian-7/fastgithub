using System.IO;
using System.Text.Json;

namespace FastGitHub.Config;

/// <summary>只保存用户真正会改的偏好。</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 18080;

    public bool LastEnabled { get; set; }
}

/// <summary>读写 %AppData%\FastGitHub\settings.json。</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastGitHub");

    public static string DefaultFilePath => Path.Combine(SettingsDirectory, "settings.json");

    public AppSettings Load(string? path = null)
    {
        string file = path ?? DefaultFilePath;
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Options)
                   ?? new AppSettings();
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings, string? path = null)
    {
        string file = path ?? DefaultFilePath;
        AtomicWrite(file, JsonSerializer.Serialize(settings, Options));
    }

    /// <summary>原子写入：先写临时文件再替换目标，避免中途被杀留下截断的 JSON。</summary>
    private static void AtomicWrite(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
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
}
