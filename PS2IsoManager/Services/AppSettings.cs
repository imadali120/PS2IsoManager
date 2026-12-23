using System.IO;
using System.Text.Json;

namespace PS2IsoManager.Services;

/// <summary>User preferences, stored as JSON under %LocalAppData%\PS2IsoManager.</summary>
public class AppSettings
{
    public string? LastPath { get; set; }
    /// <summary>"Auto" (ISO when it fits, otherwise UL), "Iso" or "Ul".</summary>
    public string FormatMode { get; set; } = "Auto";
    public bool VerifyAfterTransfer { get; set; } = true;
    public bool LookupGameNames { get; set; } = true;
    /// <summary>Keep a SHA-256 checksum of every game on the drive, for Check Game Data.</summary>
    public bool SaveChecksums { get; set; } = true;
    public string SortMode { get; set; } = "Name";

    // PS2ISOMANAGER_DATA overrides the folder (portable use, testing).
    private static readonly string SettingsDir =
        Environment.GetEnvironmentVariable("PS2ISOMANAGER_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS2IsoManager");

    private static string FilePath => Path.Combine(SettingsDir, "settings.json");

    public static string DataDirectory => SettingsDir;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();

            // First run after an update: carry over the old one-value files.
            var settings = new AppSettings();
            string oldPath = Path.Combine(SettingsDir, "settings.txt");
            if (File.Exists(oldPath))
                settings.LastPath = File.ReadAllText(oldPath).Trim();
            string oldFormat = Path.Combine(SettingsDir, "format.txt");
            if (File.Exists(oldFormat))
                settings.FormatMode = File.ReadAllText(oldFormat).Trim() == "ul" ? "Ul" : "Auto";
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
