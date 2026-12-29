using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PS2IsoManager.Services;

public enum ArtType
{
    Cover,
    BackCover,
    Disc,
    Spine,
    Logo,
    Background,
    Screenshot1,
    Screenshot2
}

/// <summary>
/// Downloads the artwork OPL can show for a game into the ART folder, named
/// the way OPL expects ({ID}_COV, _COV2, _ICO, _LAB, _LGO, _BG, _SCR, _SCR2).
/// Everything is saved as PNG: current OPL versions load no other format.
/// </summary>
public static class ArtService
{
    // Archive of the OPL Manager art database: PNG, OPL's native sizes, keyed by serial.
    private const string ArtBaseUrl = "https://raw.githubusercontent.com/Luden02/psx-ps2-opl-art-database/main/PS2/{0}/{0}_{1}.png";

    // Fallback for front covers only (JPG, keyed SLUS-20265); converted to PNG on save.
    private const string CoverFallbackUrl = "https://raw.githubusercontent.com/xlenore/ps2-covers/main/covers/default/{0}.jpg";

    private const int CoverWidth = 140;
    private const int CoverHeight = 200;

    public static readonly ArtType[] AllTypes = Enum.GetValues<ArtType>();

    private static readonly string[] LegacyExtensions = { ".jpg", ".jpeg", ".bmp" };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    static ArtService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PS2IsoManager/1.0");
    }

    /// <summary>Suffix OPL looks for on the drive.</summary>
    public static string OplSuffix(ArtType type) => type switch
    {
        ArtType.Cover => "COV",
        ArtType.BackCover => "COV2",
        ArtType.Disc => "ICO",
        ArtType.Spine => "LAB",
        ArtType.Logo => "LGO",
        ArtType.Background => "BG",
        ArtType.Screenshot1 => "SCR",
        _ => "SCR2"
    };

    /// <summary>Suffix used by the art archive (backgrounds and screenshots are numbered there).</summary>
    private static string RemoteSuffix(ArtType type) => type switch
    {
        ArtType.Background => "BG_00",
        ArtType.Screenshot1 => "SCR_00",
        ArtType.Screenshot2 => "SCR_01",
        _ => OplSuffix(type)
    };

    public static string Label(ArtType type) => type switch
    {
        ArtType.Cover => "Cover",
        ArtType.BackCover => "Back",
        ArtType.Disc => "Disc",
        ArtType.Spine => "Spine",
        ArtType.Logo => "Logo",
        ArtType.Background => "Background",
        ArtType.Screenshot1 => "Shot 1",
        _ => "Shot 2"
    };

    /// <summary>The art file for a game, PNG first, then older JPG/BMP files.</summary>
    public static string? FindExisting(string gameId, string usbPath, ArtType type)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return null;

        string artDir = Path.Combine(usbPath, "ART");
        if (!Directory.Exists(artDir)) return null;

        string stem = Path.Combine(artDir, $"{gameId}_{OplSuffix(type)}");
        if (File.Exists(stem + ".png")) return stem + ".png";
        foreach (string ext in LegacyExtensions)
        {
            if (File.Exists(stem + ext)) return stem + ext;
        }
        return null;
    }

    public static string? FindExistingCover(string gameId, string usbPath) => FindExisting(gameId, usbPath, ArtType.Cover);

    /// <summary>
    /// Downloads one piece of art unless a PNG is already there. Returns the
    /// local path, or null when no source has it for this game.
    /// </summary>
    public static async Task<string?> DownloadAsync(string gameId, string usbPath, ArtType type, CancellationToken ct = default)
    {
        if (!Iso9660Reader.IsStandardSerial(gameId)) return null;

        string id = gameId.ToUpperInvariant();
        string artDir = Path.Combine(usbPath, "ART");
        string savePath = Path.Combine(artDir, $"{id}_{OplSuffix(type)}.png");
        if (File.Exists(savePath)) return savePath;

        string? tempPath = null;
        try
        {
            byte[]? png = await FetchImageAsync(string.Format(ArtBaseUrl, id, RemoteSuffix(type)), ct);

            if (png == null && type == ArtType.Cover)
            {
                // SLUS_202.65 -> SLUS-20265
                string altId = id.Replace(".", "").Replace('_', '-');
                byte[]? jpg = await FetchImageAsync(string.Format(CoverFallbackUrl, altId), ct);
                if (jpg != null)
                    png = ToPng(jpg, CoverWidth, CoverHeight);
            }

            if (png == null) return null;

            Directory.CreateDirectory(artDir);

            // Written under a name only this call uses, then moved into place
            // without replacing anything that appeared in the meantime.
            tempPath = Path.Combine(artDir, $"{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(tempPath, png, ct);
            try
            {
                File.Move(tempPath, savePath, overwrite: false);
            }
            catch (IOException) when (File.Exists(savePath))
            {
                TryDelete(tempPath);
            }
            return savePath;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (tempPath != null) TryDelete(tempPath);
            throw;
        }
        catch
        {
            if (tempPath != null) TryDelete(tempPath);
            return null;
        }
    }

    private static async Task<byte[]?> FetchImageAsync(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;

        // Not an HTML error page
        if (!(response.Content.Headers.ContentType?.MediaType ?? "").StartsWith("image/")) return null;

        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return bytes.Length >= 100 ? bytes : null;
    }

    /// <summary>Older JPG/BMP art files that have no PNG next to them (invisible to current OPL).</summary>
    public static List<string> FindLegacyArt(string usbPath)
    {
        var result = new List<string>();
        string artDir = Path.Combine(usbPath, "ART");
        if (!Directory.Exists(artDir)) return result;

        foreach (string path in Directory.EnumerateFiles(artDir))
        {
            if (!LegacyExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) continue;
            if (!File.Exists(Path.ChangeExtension(path, ".png")))
                result.Add(path);
        }
        return result;
    }

    /// <summary>Writes a PNG copy next to an older JPG/BMP art file. The original is kept.</summary>
    public static void ConvertToPng(string path)
    {
        bool cover = Path.GetFileNameWithoutExtension(path).EndsWith("_COV", StringComparison.OrdinalIgnoreCase);
        byte[] png = cover
            ? ToPng(File.ReadAllBytes(path), CoverWidth, CoverHeight)
            : ToPng(File.ReadAllBytes(path), 640, 480);
        File.WriteAllBytes(Path.ChangeExtension(path, ".png"), png);
    }

    public static string SaveCustomCover(string sourcePath, string gameId, string usbPath)
    {
        if (string.IsNullOrWhiteSpace(gameId)) throw new ArgumentException("The game has no ID.", nameof(gameId));
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("The selected image was not found.", sourcePath);
        string artDir = Path.Combine(usbPath, "ART");
        Directory.CreateDirectory(artDir);
        string destination = Path.Combine(artDir, $"{gameId.ToUpperInvariant()}_COV.png");
        File.WriteAllBytes(destination, ToPng(File.ReadAllBytes(sourcePath), CoverWidth, CoverHeight));
        return destination;
    }

    /// <summary>Decodes any image and re-encodes it as PNG, scaled down to fit the given box.</summary>
    private static byte[] ToPng(byte[] image, int maxWidth, int maxHeight)
    {
        using var input = new MemoryStream(image);
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        double scale = Math.Min(1.0, Math.Min((double)maxWidth / frame.PixelWidth, (double)maxHeight / frame.PixelHeight));
        BitmapSource source = frame;
        if (scale < 1.0)
        {
            var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            scaled.Freeze();
            source = scaled;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
