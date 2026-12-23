using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PS2IsoManager.Services;

public static class Iso9660Reader
{
    private const int SectorSize = 2048;
    private const int PvdSector = 16;
    public const int MaxGameIdLength = 12;

    public static string? ExtractGameId(string isoPath)
    {
        try
        {
            using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(fs);

            // Read Primary Volume Descriptor at sector 16
            fs.Seek(PvdSector * SectorSize, SeekOrigin.Begin);
            var pvd = reader.ReadBytes(SectorSize);

            // Verify PVD signature (byte 0 = 1, bytes 1-5 = "CD001")
            if (pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001")
                return null;

            // Root directory record is at offset 156 in the PVD
            // Location of extent (LBA) is at offset 2 (little-endian) within the dir record
            int rootLba = BitConverter.ToInt32(pvd, 156 + 2);
            int rootSize = BitConverter.ToInt32(pvd, 156 + 10);

            // Read the root directory
            fs.Seek((long)rootLba * SectorSize, SeekOrigin.Begin);
            var rootDir = reader.ReadBytes(rootSize);

            // Find SYSTEM.CNF in the root directory
            int offset = 0;
            while (offset < rootDir.Length)
            {
                byte recordLen = rootDir[offset];
                if (recordLen == 0)
                {
                    // Skip to next sector boundary
                    offset = ((offset / SectorSize) + 1) * SectorSize;
                    if (offset >= rootDir.Length) break;
                    continue;
                }

                byte nameLen = rootDir[offset + 32];
                if (nameLen > 0 && offset + 33 + nameLen <= rootDir.Length)
                {
                    string fileName = Encoding.ASCII.GetString(rootDir, offset + 33, nameLen);
                    // ISO9660 filenames may have ";1" version suffix
                    fileName = fileName.Split(';')[0].TrimEnd('.');

                    if (fileName.Equals("SYSTEM.CNF", StringComparison.OrdinalIgnoreCase))
                    {
                        int fileLba = BitConverter.ToInt32(rootDir, offset + 2);
                        int fileSize = BitConverter.ToInt32(rootDir, offset + 10);

                        fs.Seek((long)fileLba * SectorSize, SeekOrigin.Begin);
                        var cnfData = reader.ReadBytes(Math.Clamp(fileSize, 0, 4096));
                        string cnfText = Encoding.ASCII.GetString(cnfData);

                        return ParseGameIdFromCnf(cnfText);
                    }
                }

                offset += recordLen;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ParseGameIdFromCnf(string cnfText)
    {
        // Look for BOOT2 = cdrom0:\SLUS_202.65;1 (or similar patterns)
        var match = Regex.Match(cnfText, @"BOOT2?\s*=\s*\S*\\([A-Z]{4}[_-]\d{3}\.\d{2})", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups[1].Value.ToUpperInvariant();
        }

        // Fallback: try to find a game ID pattern anywhere
        match = Regex.Match(cnfText, @"([A-Z]{4}[_-]\d{3}\.\d{2})", RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups[1].Value.ToUpperInvariant();

        // Modded / homebrew discs often boot a non-standard executable
        // (e.g. BOOT2 = cdrom0:\MYHACK.ELF;1). OPL only needs the boot file
        // name, so use it as the ID the same way USBUtil does.
        match = Regex.Match(cnfText, @"BOOT2?\s*=\s*([^\r\n;]+)", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            string bootPath = match.Groups[1].Value.Trim();
            int sep = bootPath.LastIndexOfAny(new[] { '\\', '/', ':' });
            string bootFile = (sep >= 0 ? bootPath.Substring(sep + 1) : bootPath).Trim();
            if (IsUsableGameId(bootFile))
                return bootFile.ToUpperInvariant();
        }

        return null;
    }

    /// <summary>
    /// The ul.cfg startup field holds "ul." + ID in 15 bytes, so an ID can be
    /// at most 12 ASCII characters and must be usable in a file name.
    /// </summary>
    public static bool IsUsableGameId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxGameIdLength)
            return false;
        foreach (char c in id)
        {
            if (c <= 0x20 || c > 0x7E || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0)
                return false;
        }
        return true;
    }

    public static Models.MediaType DetectMediaType(string isoPath)
    {
        var fi = new FileInfo(isoPath);
        // CD-ROM ISOs are typically under 700 MB
        return fi.Length <= 700L * 1024 * 1024 ? Models.MediaType.CD : Models.MediaType.DVD;
    }
}
