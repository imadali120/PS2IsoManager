using System.IO;
using System.Text.RegularExpressions;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

/// <summary>
/// Reads everything OPL would find in a folder: ul.cfg games and ISOs in the
/// DVD and CD folders. Does file I/O only, so it can run off the UI thread.
/// </summary>
public static class LibraryScanner
{
    // OPL treats "ID.Name.iso" as ID + title only for this exact layout.
    private static readonly Regex OldIsoNameRegex =
        new(@"^([A-Z]{4}_\d{3}\.\d{2})\.(.+)\.iso$", RegexOptions.IgnoreCase);

    public static List<GameEntry> Scan(string usbPath, CancellationToken ct = default)
    {
        var games = new List<GameEntry>();

        foreach (var entry in UlCfgService.ReadAll(Path.Combine(usbPath, "ul.cfg")))
        {
            ct.ThrowIfCancellationRequested();
            entry.Source = GameSource.UlCfg;
            entry.SizeBytes = ChunkBytes(usbPath, entry);
            games.Add(entry);
        }

        ScanIsoFolder(usbPath, MediaType.DVD, games, ct);
        ScanIsoFolder(usbPath, MediaType.CD, games, ct);
        return games;
    }

    private static long ChunkBytes(string usbPath, GameEntry entry)
    {
        long total = 0;
        foreach (string path in IsoSplitterService.ChunkPaths(usbPath, entry.DisplayName, entry.GameId, entry.ChunkCount))
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists) total += fi.Length;
            }
            catch { }
        }
        return total;
    }

    private static void ScanIsoFolder(string usbPath, MediaType mediaType, List<GameEntry> games, CancellationToken ct)
    {
        string folderPath = Path.Combine(usbPath, IsoSplitterService.FolderFor(mediaType));
        if (!Directory.Exists(folderPath)) return;

        foreach (string filePath in Directory.EnumerateFiles(folderPath, "*.iso"))
        {
            ct.ThrowIfCancellationRequested();
            games.Add(ReadIso(filePath, mediaType));
        }
    }

    public static GameEntry ReadIso(string filePath, MediaType mediaType)
    {
        string fileName = Path.GetFileName(filePath);
        var match = OldIsoNameRegex.Match(fileName);

        string gameId;
        string displayName;

        if (match.Success)
        {
            gameId = match.Groups[1].Value.ToUpperInvariant();
            displayName = match.Groups[2].Value;
        }
        else
        {
            // Plain "Name.iso": OPL reads the ID from the disc, so do the same.
            // ISOs without a readable ID are still listed, just without one.
            gameId = Iso9660Reader.ExtractGameId(filePath) ?? string.Empty;
            displayName = Path.GetFileNameWithoutExtension(fileName);
        }

        long size = 0;
        try { size = new FileInfo(filePath).Length; } catch { }

        return new GameEntry
        {
            DisplayName = displayName,
            GameId = gameId,
            ChunkCount = 1,
            Media = mediaType,
            Source = GameSource.Iso,
            IsoFileName = fileName,
            SizeBytes = size
        };
    }
}
