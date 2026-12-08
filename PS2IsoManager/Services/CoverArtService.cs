using System.IO;
using System.Net.Http;

namespace PS2IsoManager.Services;

public enum CoverArtSource
{
    Ps2Launcher,
    Opl
}

public sealed record Ps2LauncherAssetsResult(string? CoverPath, string? LogoPath);

public class CoverArtService
{
    public const string OplArtFolder = "ART";
    public const string Ps2LauncherArtFolder = "ARTL";
    public const string Ps2LauncherLogoFolder = "LOGO";
    public const string Ps2LauncherBaseUrl = "http://ps2api.appdadz.com";

    private static readonly byte[] PngSignature = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static CoverArtService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PS2IsoManager/1.0");
    }

    // Classic OPL cover URL templates — {0} is replaced with the game ID variant
    private static readonly string[] OplCoverSources =
    {
        "https://raw.githubusercontent.com/xlenore/ps2-covers/main/covers/default/{0}.jpg",
        "https://raw.githubusercontent.com/xlenore/ps2-covers/main/covers/default/{0}.png",
    };

    public static string GetFolderName(CoverArtSource source) =>
        source == CoverArtSource.Ps2Launcher ? Ps2LauncherArtFolder : OplArtFolder;

    public static string BuildPs2LauncherCoverUrl(string gameId, string extension = "jpg")
    {
        string normalized = gameId.Trim().ToUpperInvariant();
        string cleanExt = extension.TrimStart('.').ToLowerInvariant();
        return $"{Ps2LauncherBaseUrl}/art/{normalized}_COV.{cleanExt}";
    }

    public static string BuildPs2LauncherLogoUrl(string gameId)
    {
        string normalized = gameId.Trim().ToUpperInvariant();
        return $"{Ps2LauncherBaseUrl}/logo/{normalized}_LOGO.png";
    }

    public static bool IsValidImageBytes(byte[]? bytes, bool? expectJpeg = null)
    {
        if (bytes == null || bytes.Length < 1024)
            return false;

        bool isJpeg = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;
        bool isPng = bytes.Length >= PngSignature.Length &&
                     bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature);

        if (expectJpeg == true)
            return isJpeg;
        if (expectJpeg == false)
            return isPng;

        return isJpeg || isPng;
    }

    /// <summary>
    /// Downloads classic OPL DVD cover art from xlenore/ps2-covers into the ART folder.
    /// </summary>
    public static Task<string?> DownloadCoverAsync(
        string gameId,
        string outputDir,
        IProgress<string>? status = null,
        CancellationToken ct = default) =>
        DownloadOplCoverAsync(gameId, outputDir, status, ct, httpClient: null);

    public static async Task<string?> DownloadOplCoverAsync(
        string gameId,
        string outputDir,
        IProgress<string>? status = null,
        CancellationToken ct = default,
        HttpClient? httpClient = null)
    {
        string normalizedId = gameId.Trim().ToUpperInvariant();
        string artDir = Path.Combine(outputDir, OplArtFolder);

        // Check if already exists in ART
        string? existing = FindExistingCoverInFolder(normalizedId, outputDir, OplArtFolder);
        if (existing != null)
            return existing;

        var client = httpClient ?? Http;
        string[] idVariants = GetIdVariants(normalizedId);

        foreach (string variant in idVariants)
        {
            foreach (string sourceTemplate in OplCoverSources)
            {
                ct.ThrowIfCancellationRequested();

                string url = string.Format(sourceTemplate, variant);
                bool isPng = url.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                string savePath = Path.Combine(artDir, $"{normalizedId}_COV{(isPng ? ".png" : ".jpg")}");

                status?.Report($"Trying OPL art ({variant})...");

                string? result = await TryDownloadAsync(client, url, savePath, expectJpeg: !isPng, ct);
                if (result != null)
                    return result;
            }
        }

        return null;
    }

    /// <summary>
    /// Downloads PS2 Launcher cover art (into ARTL/) and optional game logo (into LOGO/)
    /// from the official PS2 Launcher server (http://ps2api.appdadz.com).
    /// </summary>
    public static async Task<Ps2LauncherAssetsResult> DownloadPs2LauncherAssetsAsync(
        string gameId,
        string outputDir,
        bool downloadLogo = true,
        IProgress<string>? status = null,
        CancellationToken ct = default,
        HttpClient? httpClient = null)
    {
        string normalizedId = gameId.Trim().ToUpperInvariant();
        var client = httpClient ?? Http;

        string? coverPath = FindExistingCoverInFolder(normalizedId, outputDir, Ps2LauncherArtFolder);
        if (coverPath == null)
        {
            string artlDir = Path.Combine(outputDir, Ps2LauncherArtFolder);
            (string Ext, bool ExpectJpeg)[] coverCandidates =
            {
                ("jpg", true),
                ("png", false)
            };

            foreach (var (ext, expectJpeg) in coverCandidates)
            {
                ct.ThrowIfCancellationRequested();

                string url = BuildPs2LauncherCoverUrl(normalizedId, ext);
                string savePath = Path.Combine(artlDir, $"{normalizedId}_COV.{ext}");

                status?.Report($"Fetching PS2L cover ({normalizedId}.{ext})...");
                string? result = await TryDownloadAsync(client, url, savePath, expectJpeg, ct);
                if (result != null)
                {
                    coverPath = result;
                    break;
                }
            }
        }

        string? logoPath = FindExistingLogo(normalizedId, outputDir);
        if (downloadLogo && logoPath == null)
        {
            ct.ThrowIfCancellationRequested();

            string logoDir = Path.Combine(outputDir, Ps2LauncherLogoFolder);
            string logoUrl = BuildPs2LauncherLogoUrl(normalizedId);
            string logoSavePath = Path.Combine(logoDir, $"{normalizedId}_LOGO.png");

            status?.Report($"Fetching PS2L logo ({normalizedId})...");
            logoPath = await TryDownloadAsync(client, logoUrl, logoSavePath, expectJpeg: false, ct);
        }

        return new Ps2LauncherAssetsResult(coverPath, logoPath);
    }

    /// <summary>
    /// Generate all common ID format variants from a game ID.
    /// e.g. SCES_516.08 → [SCES_516.08, SCES-51608, SCES_51608, ...]
    /// </summary>
    private static string[] GetIdVariants(string gameId)
    {
        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { gameId };

        string noDots = gameId.Replace(".", "");
        variants.Add(noDots);

        string hyphen = gameId.Replace('_', '-');
        variants.Add(hyphen);

        string hyphenNoDots = noDots.Replace('_', '-');
        variants.Add(hyphenNoDots);

        variants.Add(gameId.ToLowerInvariant());
        variants.Add(hyphenNoDots.ToLowerInvariant());

        return variants.ToArray();
    }

    private static async Task<string?> TryDownloadAsync(
        HttpClient client,
        string url,
        string savePath,
        bool? expectJpeg,
        CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            string contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            bool allowedContentType =
                contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                contentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(contentType);

            if (!allowedContentType)
                return null;

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);

            if (!IsValidImageBytes(bytes, expectJpeg))
                return null;

            string? dir = Path.GetDirectoryName(savePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            await File.WriteAllBytesAsync(savePath, bytes, ct);
            return savePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Finds an existing cover image preferring ARTL (PS2 Launcher) and falling back to ART (OPL).
    /// </summary>
    public static string? FindExistingCover(string gameId, string outputDir) =>
        FindExistingCover(gameId, outputDir, CoverArtSource.Ps2Launcher, fallbackToOther: true);

    public static string? FindExistingCover(
        string gameId,
        string outputDir,
        CoverArtSource preferredSource,
        bool fallbackToOther = false)
    {
        string primaryFolder = GetFolderName(preferredSource);
        string? primary = FindExistingCoverInFolder(gameId, outputDir, primaryFolder);
        if (primary != null || !fallbackToOther)
            return primary;

        string secondaryFolder = preferredSource == CoverArtSource.Ps2Launcher
            ? OplArtFolder
            : Ps2LauncherArtFolder;
        return FindExistingCoverInFolder(gameId, outputDir, secondaryFolder);
    }

    public static string? FindExistingCoverInFolder(string gameId, string outputDir, string folderName) =>
        FindExistingAssetInFolder(gameId, outputDir, folderName, "_COV", new[] { ".png", ".jpg", ".jpeg", ".bmp" });

    public static string? FindExistingLogo(string gameId, string outputDir) =>
        FindExistingAssetInFolder(gameId, outputDir, Ps2LauncherLogoFolder, "_LOGO", new[] { ".png", ".jpg", ".jpeg" });

    private static string? FindExistingAssetInFolder(
        string gameId,
        string outputDir,
        string folderName,
        string suffix,
        string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(outputDir))
            return null;

        string folderPath = Path.Combine(outputDir, folderName);
        if (!Directory.Exists(folderPath))
            return null;

        foreach (string ext in extensions)
        {
            string path = Path.Combine(folderPath, gameId + suffix + ext);
            if (File.Exists(path))
                return path;
        }

        try
        {
            var files = Directory.GetFiles(folderPath, $"{gameId}{suffix}.*");
            if (files.Length > 0)
                return files[0];
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Deletes cover art and logo files for a game across ART, ARTL, and LOGO folders.
    /// </summary>
    public static void DeleteCover(string gameId, string rootDir) =>
        DeleteAllArtAssets(gameId, rootDir);

    public static void DeleteAllArtAssets(string gameId, string rootDir)
    {
        TryDeleteFile(FindExistingCoverInFolder(gameId, rootDir, OplArtFolder));
        TryDeleteFile(FindExistingCoverInFolder(gameId, rootDir, Ps2LauncherArtFolder));
        TryDeleteFile(FindExistingLogo(gameId, rootDir));
    }

    private static void TryDeleteFile(string? path)
    {
        if (path != null && File.Exists(path))
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Ignore delete failures (e.g., transient lock)
            }
        }
    }
}
