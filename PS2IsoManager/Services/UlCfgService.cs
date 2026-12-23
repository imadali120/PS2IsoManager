using System.IO;
using System.Text;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

/// <summary>
/// Reads and writes ul.cfg. Records are handled as raw 64-byte blocks so that
/// entries this app does not touch are preserved byte-for-byte (including
/// names written by other tools with non-ASCII bytes).
/// </summary>
public static class UlCfgService
{
    private const int RecordSize = 64;
    private const int NameSize = 32;
    private const int IdOffset = 0x20;
    private const int IdSize = 15;
    private const byte UsbExtremeMagic = 0x08;

    /// <summary>Byte-transparent encoding: every byte maps to one char and back.</summary>
    public static readonly Encoding NameEncoding = Encoding.Latin1;

    public static List<GameEntry> ReadAll(string ulCfgPath)
    {
        return ReadRecords(ulCfgPath).Select(ParseRecord).ToList();
    }

    private static List<byte[]> ReadRecords(string ulCfgPath)
    {
        var records = new List<byte[]>();
        if (!File.Exists(ulCfgPath))
            return records;

        var data = File.ReadAllBytes(ulCfgPath);

        // A trailing partial record (damaged file) is ignored, and dropped on
        // the next write so later records stay aligned.
        int count = data.Length / RecordSize;
        for (int i = 0; i < count; i++)
        {
            var record = new byte[RecordSize];
            Array.Copy(data, i * RecordSize, record, 0, RecordSize);
            records.Add(record);
        }

        return records;
    }

    private static GameEntry ParseRecord(byte[] record)
    {
        // 0x00: 32 bytes display name (null-padded)
        string displayName = ReadCString(record, 0, NameSize);

        // 0x20: 15 bytes "ul." + Game ID (null-padded)
        string idField = ReadCString(record, IdOffset, IdSize);
        string gameId = idField.StartsWith("ul.") ? idField.Substring(3) : idField;

        // 0x2F: 1 byte chunk count
        byte chunkCount = record[0x2F];

        // 0x30: 1 byte media type
        var media = record[0x30] == (byte)MediaType.CD ? MediaType.CD : MediaType.DVD;

        return new GameEntry
        {
            DisplayName = displayName,
            GameId = gameId,
            ChunkCount = chunkCount,
            Media = media
        };
    }

    private static string ReadCString(byte[] data, int offset, int maxLength)
    {
        int length = Array.IndexOf(data, (byte)0, offset, maxLength) - offset;
        if (length < 0) length = maxLength;
        return NameEncoding.GetString(data, offset, length);
    }

    private static bool Matches(byte[] record, string gameId, string displayName)
    {
        var entry = ParseRecord(record);
        return entry.GameId.Equals(gameId, StringComparison.OrdinalIgnoreCase)
            && entry.DisplayName == displayName;
    }

    private static void WriteRecords(string ulCfgPath, List<byte[]> records)
    {
        // Write to a temp file first so a failure mid-write (USB pulled, disk
        // full) cannot leave a truncated ul.cfg that hides every game.
        string tempPath = ulCfgPath + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
        {
            foreach (var record in records)
                fs.Write(record, 0, record.Length);
        }
        File.Move(tempPath, ulCfgPath, overwrite: true);
    }

    public static void AppendEntry(string ulCfgPath, GameEntry entry)
    {
        var records = ReadRecords(ulCfgPath);
        records.Add(BuildRecord(entry));
        WriteRecords(ulCfgPath, records);
    }

    /// <summary>
    /// Removes the record with this ID and name. Two games may share an ID
    /// (e.g. a mod and the original), so the name is part of the identity.
    /// Returns false if no such record exists.
    /// </summary>
    public static bool DeleteEntry(string ulCfgPath, string gameId, string displayName)
    {
        var records = ReadRecords(ulCfgPath);
        int index = records.FindIndex(r => Matches(r, gameId, displayName));
        if (index < 0)
            return false;

        records.RemoveAt(index);
        WriteRecords(ulCfgPath, records);
        return true;
    }

    /// <summary>
    /// Changes the display name of the record with this ID and name, leaving
    /// the rest of the record and all other records untouched.
    /// Returns false if no such record exists.
    /// </summary>
    public static bool RenameEntry(string ulCfgPath, string gameId, string oldName, string newName)
    {
        var records = ReadRecords(ulCfgPath);
        int index = records.FindIndex(r => Matches(r, gameId, oldName));
        if (index < 0)
            return false;

        WriteName(records[index], newName);
        WriteRecords(ulCfgPath, records);
        return true;
    }

    /// <summary>True when the file length is not a whole number of records.</summary>
    public static bool HasPartialRecord(string ulCfgPath)
    {
        return File.Exists(ulCfgPath) && new FileInfo(ulCfgPath).Length % RecordSize != 0;
    }

    /// <summary>Rewrites the file from its complete records, dropping a damaged tail.</summary>
    public static void TrimPartialRecord(string ulCfgPath)
    {
        WriteRecords(ulCfgPath, ReadRecords(ulCfgPath));
    }

    /// <summary>Removes later records that repeat an earlier ID and name. Returns how many were removed.</summary>
    public static int RemoveDuplicates(string ulCfgPath)
    {
        var records = ReadRecords(ulCfgPath);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int before = records.Count;
        records.RemoveAll(r =>
        {
            var e = ParseRecord(r);
            return !seen.Add(e.GameId.ToUpperInvariant() + "\n" + e.DisplayName);
        });
        if (records.Count != before)
            WriteRecords(ulCfgPath, records);
        return before - records.Count;
    }

    /// <summary>Sets the number of parts recorded for a game. Returns false if it is not listed.</summary>
    public static bool SetChunkCount(string ulCfgPath, string gameId, string displayName, byte chunkCount)
    {
        var records = ReadRecords(ulCfgPath);
        int index = records.FindIndex(r => Matches(r, gameId, displayName));
        if (index < 0)
            return false;

        records[index][0x2F] = chunkCount;
        WriteRecords(ulCfgPath, records);
        return true;
    }

    /// <summary>Changes the CD/DVD flag of a game. Returns false if it is not listed.</summary>
    public static bool SetMedia(string ulCfgPath, string gameId, string displayName, MediaType media)
    {
        var records = ReadRecords(ulCfgPath);
        int index = records.FindIndex(r => Matches(r, gameId, displayName));
        if (index < 0)
            return false;

        records[index][0x30] = (byte)media;
        WriteRecords(ulCfgPath, records);
        return true;
    }

    private static readonly object BackupLock = new();
    private static HashSet<string>? _backedUpInScope;

    /// <summary>
    /// Copies ul.cfg to ul.cfg.bak (overwriting an older backup). Inside a
    /// <see cref="BeginBackupScope"/> only the first call per file copies, so
    /// the backup stays the file as it was before a run of several repairs.
    /// </summary>
    public static void Backup(string ulCfgPath)
    {
        lock (BackupLock)
        {
            if (_backedUpInScope != null && !_backedUpInScope.Add(Path.GetFullPath(ulCfgPath)))
                return;
            if (File.Exists(ulCfgPath))
                File.Copy(ulCfgPath, ulCfgPath + ".bak", overwrite: true);
        }
    }

    /// <summary>Until disposed, each ul.cfg is backed up at most once.</summary>
    public static IDisposable BeginBackupScope()
    {
        lock (BackupLock) _backedUpInScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new BackupScope();
    }

    private sealed class BackupScope : IDisposable
    {
        public void Dispose()
        {
            lock (BackupLock) _backedUpInScope = null;
        }
    }

    private static void WriteName(byte[] record, string displayName)
    {
        Array.Clear(record, 0, NameSize);
        var nameBytes = NameEncoding.GetBytes(displayName);
        Array.Copy(nameBytes, 0, record, 0, Math.Min(nameBytes.Length, NameSize));
    }

    private static byte[] BuildRecord(GameEntry entry)
    {
        var record = new byte[RecordSize];

        // 0x00: Display name (32 bytes, null-padded)
        WriteName(record, entry.DisplayName);

        // 0x20: "ul." + Game ID (15 bytes, null-padded)
        var idBytes = NameEncoding.GetBytes("ul." + entry.GameId);
        Array.Copy(idBytes, 0, record, IdOffset, Math.Min(idBytes.Length, IdSize));

        // 0x2F: Chunk count
        record[0x2F] = entry.ChunkCount;

        // 0x30: Media type
        record[0x30] = (byte)entry.Media;

        // 0x35: USBExtreme magic
        record[0x35] = UsbExtremeMagic;

        return record;
    }
}
