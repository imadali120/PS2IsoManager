using System.IO;
using System.Text.Json;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

/// <summary>
/// SHA-256 checksums of the games on a drive, kept in one small file in the
/// drive's root so they travel with it. A checksum is that of the game's ISO
/// data, so it stays valid when a game is renamed or converted between ISO
/// and UL. Games are matched by ID and size.
/// </summary>
public static class ChecksumStore
{
    public const string FileName = "PS2IsoManager.checksums.json";

    public sealed class Entry
    {
        public string Id { get; set; } = string.Empty;
        public long Size { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        /// <summary>Date the checksum was saved (yyyy-MM-dd).</summary>
        public string Recorded { get; set; } = string.Empty;
    }

    private sealed class StoreFile
    {
        public int Version { get; set; } = 1;
        public List<Entry> Games { get; set; } = new();
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string PathFor(string usbPath) => Path.Combine(usbPath, FileName);

    /// <summary>All saved checksums. A missing or unreadable file counts as none.</summary>
    public static List<Entry> Load(string usbPath)
    {
        lock (Gate)
        {
            try
            {
                return Read(PathFor(usbPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new List<Entry>();
            }
        }
    }

    // A file that is not valid JSON holds nothing worth keeping; a file that
    // cannot be read at all throws, so it is never replaced by an empty one.
    private static List<Entry> Read(string path)
    {
        if (!File.Exists(path)) return new List<Entry>();
        try
        {
            var file = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path));
            return file?.Games?.Where(e => e != null && e.Id != null && e.Sha256 is { Length: 64 }).ToList()
                   ?? new List<Entry>();
        }
        catch (JsonException)
        {
            return new List<Entry>();
        }
    }

    /// <summary>Saved checksums for games with this ID, of any size.</summary>
    public static List<Entry> Find(string usbPath, string gameId)
    {
        return Load(usbPath).Where(e => SameId(e.Id, gameId)).ToList();
    }

    /// <summary>
    /// Saves a checksum. Two different games can share ID and size (two
    /// builds of a mod), so an existing one is kept alongside the new one.
    /// Returns false when it could not be written; that never fails the
    /// operation it belongs to.
    /// </summary>
    public static bool Record(string usbPath, string gameId, long size, byte[] hash)
    {
        string hex = Convert.ToHexString(hash);
        return Change(usbPath, games =>
        {
            if (games.Any(e => SameId(e.Id, gameId) && e.Size == size && e.Sha256.Equals(hex, StringComparison.OrdinalIgnoreCase)))
                return false;
            games.Add(NewEntry(gameId, size, hex));
            return true;
        });
    }

    /// <summary>Saves a checksum only when none exists for this ID and size.</summary>
    public static bool RecordIfAbsent(string usbPath, string gameId, long size, byte[] hash)
    {
        string hex = Convert.ToHexString(hash);
        return Change(usbPath, games =>
        {
            if (games.Any(e => SameId(e.Id, gameId) && e.Size == size))
                return false;
            games.Add(NewEntry(gameId, size, hex));
            return true;
        });
    }

    /// <summary>Drops the checksums for a game that was deleted.</summary>
    public static void Forget(string usbPath, string gameId, long size)
    {
        if (!File.Exists(PathFor(usbPath))) return;
        Change(usbPath, games => games.RemoveAll(e => SameId(e.Id, gameId) && e.Size == size) > 0);
    }

    /// <summary>
    /// True when a checksum is saved for this ID and size and <paramref name="hash"/>
    /// is not it: the data has changed since it was saved.
    /// </summary>
    public static bool Contradicts(string usbPath, string gameId, long size, byte[] hash)
    {
        string hex = Convert.ToHexString(hash);
        var same = Find(usbPath, gameId).Where(e => e.Size == size).ToList();
        return same.Count > 0 && !same.Any(e => e.Sha256.Equals(hex, StringComparison.OrdinalIgnoreCase));
    }

    private static Entry NewEntry(string gameId, long size, string hex) => new()
    {
        Id = gameId,
        Size = size,
        Sha256 = hex,
        Recorded = DateTime.Now.ToString("yyyy-MM-dd")
    };

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Change(string usbPath, Func<List<Entry>, bool> edit)
    {
        lock (Gate)
        {
            try
            {
                string path = PathFor(usbPath);
                var games = Read(path);
                if (!edit(games)) return true;

                // Write the new file completely before it replaces the old one.
                string temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new StoreFile { Games = games }, Json));
                File.Move(temp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }
    }
}

public enum DataCheckStatus
{
    /// <summary>The data equals the saved checksum.</summary>
    Match,
    /// <summary>No checksum was saved yet; this check saved one.</summary>
    Recorded,
    /// <summary>The data differs from the saved checksum.</summary>
    Damaged
}

public readonly record struct DataCheckResult(DataCheckStatus Status, string Detail);

/// <summary>Reads a game in full and compares it with its saved checksum.</summary>
public static class GameDataChecker
{
    /// <summary>The files that hold a game's data, in order.</summary>
    public static string[] FilesOf(string usbPath, GameEntry game)
    {
        return game.Source == GameSource.Iso
            ? new[] { Path.Combine(usbPath, IsoSplitterService.FolderFor(game.Media), game.IsoFileName ?? string.Empty) }
            : IsoSplitterService.ChunkPaths(usbPath, game.DisplayName, game.GameId, game.ChunkCount);
    }

    /// <param name="onlyGameWithThisId">
    /// False when other games on the drive share the ID; a saved checksum of
    /// another size may then belong to one of those.
    /// </param>
    public static async Task<DataCheckResult> CheckAsync(
        string usbPath,
        GameEntry game,
        bool onlyGameWithThisId,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        string[] files = FilesOf(usbPath, game);
        if (files.Length == 0)
            throw new IOException("ul.cfg lists no parts for this game. Run Tools → Verify Library.");

        long size = 0;
        foreach (string file in files)
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                throw new FileNotFoundException($"\"{Path.GetFileName(file)}\" is missing. Run Tools → Verify Library.");
            size += info.Length;
        }

        var saved = ChecksumStore.Find(usbPath, game.GameId);
        var sameSize = saved.Where(e => e.Size == size).ToList();

        // A different size needs no reading to be known as changed.
        if (sameSize.Count == 0 && saved.Count > 0 && onlyGameWithThisId)
        {
            return new DataCheckResult(DataCheckStatus.Damaged,
                $"It is {LibraryVerifier.FormatSize(size)} now, but was {LibraryVerifier.FormatSize(saved[0].Size)} when its checksum was saved on {saved[0].Recorded}.");
        }

        var (hash, bytes) = await IsoSplitterService.HashFilesAsync(files, size, TransferPhase.Writing, progress, ct);
        if (bytes != size)
            throw new IOException("The game's files changed size while they were being read.");

        if (sameSize.Count == 0)
        {
            bool written = ChecksumStore.Record(usbPath, game.GameId, size, hash);
            return new DataCheckResult(DataCheckStatus.Recorded,
                written ? "Checksum saved." : "The checksum could not be saved to the drive.");
        }

        string hex = Convert.ToHexString(hash);
        if (sameSize.Any(e => e.Sha256.Equals(hex, StringComparison.OrdinalIgnoreCase)))
            return new DataCheckResult(DataCheckStatus.Match, string.Empty);

        return new DataCheckResult(DataCheckStatus.Damaged,
            $"The data no longer equals the checksum saved on {sameSize[0].Recorded}.");
    }
}
