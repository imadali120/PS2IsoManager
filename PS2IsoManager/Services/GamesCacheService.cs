using System.IO;
using System.Text;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

/// <summary>
/// Reads and updates OPL / PS2-Launcher binary ISO list cache files (DVD/games.bin and CD/games.bin).
/// Layout matches C struct <c>base_game_info_t</c> (188 bytes, MIPS/x86 little-endian):
///   0..160 (161 B): char name[161]
/// 161..173 ( 13 B): char startup[13]
/// 174..178 (  5 B): char extension[5]
///      179 (  1 B): u8 parts
///      180 (  1 B): u8 media (0x12 = CD, 0x14 = DVD)
///      181 (  1 B): u8 format (0 = USBLD, 1 = OLD_ISO, 2 = ISO)
/// 182..183 (  2 B): alignment padding
/// 184..187 (  4 B): u32 sizeMB
/// </summary>
public static class GamesCacheService
{
    public const int EntrySize = 188;
    private const int NameOffset = 0;
    private const int NameMaxBytes = 160;
    private const int StartupOffset = 161;
    private const int StartupMaxBytes = 12;
    private const int ExtensionOffset = 174;
    private const int ExtensionMaxBytes = 4;
    private const int PartsOffset = 179;
    private const int MediaOffset = 180;
    private const int FormatOffset = 181;
    private const byte MediaCd = 0x12;
    private const byte MediaDvd = 0x14;
    private const byte FormatOldIso = 1;

    public static string GetCachePath(string rootDir, MediaType media) =>
        Path.Combine(rootDir, IsoSplitterService.GetMediaFolder(media), "games.bin");

    /// <summary>
    /// Updates the matching entry in DVD/games.bin or CD/games.bin when an ISO game is renamed.
    /// Returns true if an existing games.bin entry was updated.
    /// </summary>
    public static bool RenameEntry(
        string rootDir,
        MediaType media,
        string gameId,
        string oldIsoFileName,
        string newDisplayName,
        string newIsoFileName)
    {
        string cachePath = GetCachePath(rootDir, media);
        if (!File.Exists(cachePath))
            return false;

        byte[] data = File.ReadAllBytes(cachePath);
        if (data.Length == 0 || data.Length % EntrySize != 0)
        {
            // Corrupted cache file: remove so OPL/PS2L regenerates it cleanly
            TryDeleteFile(cachePath);
            return false;
        }

        string normalizedId = gameId.Trim().ToUpperInvariant();
        string safeName = IsoSplitterService.SanitizeFileName(newDisplayName, normalizedId);
        string newExt = Path.GetExtension(newIsoFileName);
        if (string.IsNullOrEmpty(newExt))
            newExt = ".iso";

        int entryCount = data.Length / EntrySize;
        bool updated = false;

        for (int i = 0; i < entryCount; i++)
        {
            int baseOffset = i * EntrySize;
            string cachedName = ReadNullTerminatedString(data, baseOffset + NameOffset, NameMaxBytes + 1);
            string cachedStartup = ReadNullTerminatedString(data, baseOffset + StartupOffset, StartupMaxBytes + 1);
            string cachedExt = ReadNullTerminatedString(data, baseOffset + ExtensionOffset, ExtensionMaxBytes + 1);

            bool startupMatch = !string.IsNullOrEmpty(cachedStartup) &&
                                cachedStartup.Equals(normalizedId, StringComparison.OrdinalIgnoreCase);
            bool oldIsoMatch = !string.IsNullOrEmpty(oldIsoFileName) &&
                               (oldIsoFileName.Equals(cachedName + cachedExt, StringComparison.OrdinalIgnoreCase) ||
                                oldIsoFileName.Equals($"{cachedStartup}.{cachedName}{cachedExt}", StringComparison.OrdinalIgnoreCase));

            if (!startupMatch && !oldIsoMatch)
                continue;

            WriteNullTerminatedString(data, baseOffset + NameOffset, NameMaxBytes + 1, safeName);
            WriteNullTerminatedString(data, baseOffset + StartupOffset, StartupMaxBytes + 1, normalizedId);
            WriteNullTerminatedString(data, baseOffset + ExtensionOffset, ExtensionMaxBytes + 1, newExt);
            data[baseOffset + PartsOffset] = 1;
            data[baseOffset + MediaOffset] = media == MediaType.CD ? MediaCd : MediaDvd;
            data[baseOffset + FormatOffset] = FormatOldIso;
            data[baseOffset + FormatOffset + 1] = 0;
            data[baseOffset + FormatOffset + 2] = 0;
            updated = true;
        }

        if (updated)
        {
            File.WriteAllBytes(cachePath, data);
        }

        return updated;
    }

    internal static string ReadNullTerminatedString(byte[] buffer, int offset, int maxLength)
    {
        int len = 0;
        while (len < maxLength && buffer[offset + len] != 0)
            len++;

        return Encoding.UTF8.GetString(buffer, offset, len);
    }

    internal static void WriteNullTerminatedString(byte[] buffer, int offset, int fieldLength, string value)
    {
        Array.Clear(buffer, offset, fieldLength);
        if (string.IsNullOrEmpty(value))
            return;

        byte[] encoded = Encoding.UTF8.GetBytes(value);
        int copyLen = Math.Min(encoded.Length, fieldLength - 1);
        Array.Copy(encoded, 0, buffer, offset, copyLen);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
