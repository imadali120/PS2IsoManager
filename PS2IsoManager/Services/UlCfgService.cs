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
