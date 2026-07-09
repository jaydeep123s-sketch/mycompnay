using System.IO;
using System.Text.Json;

namespace OverlayApp.Services;

public class AppSettings
{
    public string Provider { get; set; } = "together"; // "together" | "groq"
    public string Model { get; set; } = "openai/gpt-oss-120b";
    public string TogetherApiKey { get; set; } = string.Empty;
    public string GroqApiKey { get; set; } = string.Empty;
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public int MicDeviceIndex { get; set; } = -1; // -1 = use Windows default recording device
}

public static class SettingsService
{
    private static readonly string FolderPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OverlayApp");

    private static readonly string FilePath = Path.Combine(FolderPath, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null) return settings;
            }
        }
        catch
        {
            // fall through to defaults on any read/parse error
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(FolderPath);
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(FilePath, json);
    }
}
