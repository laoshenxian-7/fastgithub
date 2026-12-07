using System.IO;
using System.Text.Json;

namespace FastGitHub.Config;

/// <summary>只保存用户真正会改的偏好。</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 18080;

    public bool RememberLastState { get; set; }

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
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(settings, Options));
    }
}
