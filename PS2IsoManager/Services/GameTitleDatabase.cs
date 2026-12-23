using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace PS2IsoManager.Services;

/// <summary>
/// Game titles by serial, from the GameDB-PS2 project. The list (about 0.6 MB)
/// is downloaded once, cached under %LocalAppData%, and refreshed monthly.
/// </summary>
public static class GameTitleDatabase
{
    private const string SourceUrl = "https://github.com/niemasd/GameDB-PS2/releases/latest/download/PS2.titles.json";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim LoadLock = new(1, 1);
    private static Dictionary<string, string>? _titles;

    static GameTitleDatabase()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PS2IsoManager/1.0");
    }

    private static string CachePath => Path.Combine(AppSettings.DataDirectory, "PS2.titles.json");

    public static bool IsLoaded => _titles != null;
    public static int Count => _titles?.Count ?? 0;

    /// <summary>
    /// Loads the list from the cache, downloading it when missing or stale.
    /// Never throws: without a network connection lookups simply find nothing.
    /// </summary>
    public static async Task<bool> EnsureLoadedAsync(bool forceDownload = false, CancellationToken ct = default)
    {
        await LoadLock.WaitAsync(ct);
        try
        {
            if (_titles != null && !forceDownload)
                return true;

            bool cached = File.Exists(CachePath);
            bool stale = cached && DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) > MaxAge;

            if (!cached || stale || forceDownload)
            {
                try
                {
                    byte[] data = await Http.GetByteArrayAsync(SourceUrl, ct);
                    var parsed = Parse(data);
                    if (parsed.Count > 1000) // sanity: a real list, not an error page
                    {
                        Directory.CreateDirectory(AppSettings.DataDirectory);
                        await File.WriteAllBytesAsync(CachePath, data, ct);
                        _titles = parsed;
                        return true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* offline: fall back to the cache below */ }
            }

            if (_titles == null && File.Exists(CachePath))
            {
                try { _titles = Parse(await File.ReadAllBytesAsync(CachePath, ct)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            return _titles != null;
        }
        finally
        {
            LoadLock.Release();
        }
    }

    private static Dictionary<string, string> Parse(byte[] json)
    {
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        return new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Title for an ID such as SLUS_202.65, or null when unknown.</summary>
    public static string? Lookup(string? gameId)
    {
        if (_titles == null || !Iso9660Reader.IsStandardSerial(gameId))
            return null;

        // SLUS_202.65 -> SLUS-20265
        string key = gameId!.Replace(".", "").Replace('_', '-');
        return _titles.TryGetValue(key, out var title) && !string.IsNullOrWhiteSpace(title) ? title.Trim() : null;
    }

    /// <summary>
    /// Shortens a title to fit OPL's name field: drops bracketed edition notes
    /// first, then cuts at a word boundary.
    /// </summary>
    public static string Fit(string title, int maxLength)
    {
        string result = ToAscii(title).Trim();
        if (result.Length <= maxLength) return result;

        int bracket = result.IndexOfAny(new[] { '[', '(' });
        if (bracket > 0)
        {
            string trimmed = result.Substring(0, bracket).Trim();
            if (trimmed.Length > 0) result = trimmed;
        }
        if (result.Length <= maxLength) return result;

        result = result.Substring(0, maxLength);
        int space = result.LastIndexOf(' ');
        if (space >= maxLength * 2 / 3) result = result.Substring(0, space);
        return result.TrimEnd(' ', '-', ':', ',');
    }

    private static string ToAscii(string text)
    {
        // OPL's font has no accented or typographic characters.
        string normalized = text.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c switch
            {
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' => '-',
                _ => c <= 0x7E && c >= 0x20 ? c : '?'
            });
        }
        return sb.ToString().Replace("?", "");
    }
}
