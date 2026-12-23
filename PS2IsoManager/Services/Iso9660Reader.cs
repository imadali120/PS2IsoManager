using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace PS2IsoManager.Services;

public static class Iso9660Reader
{
    private const int SectorSize = 2048;
    private const int PvdSector = 16;
    public const int MaxGameIdLength = 12;   // UL startup field ("ul." + 12 bytes)
    public const int MaxIsoGameIdLength = 11; // OPL keeps 11 characters when it reads the ID from an ISO
    public const int MaxUlNameLength = 32;   // UL_GAME_NAME_MAX in OPL
    public const int MaxIsoNameLength = 160; // ISO_GAME_NAME_MAX in OPL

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
        // The ID OPL needs is the name of the executable the disc boots:
        //   BOOT2 = cdrom0:\SLUS_202.65;1
        // Modded / homebrew discs often boot something else, e.g.
        //   BOOT2 = cdrom0:\MYHACK.ELF;1
        // so take whatever the BOOT2 line really says (as USBUtil does)
        // rather than hunting for a serial-shaped string first.
        var boot = Regex.Match(cnfText, @"^\s*BOOT2?\s*=\s*([^\r\n;]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (boot.Success)
        {
            string bootFile = boot.Groups[1].Value.Trim();
            int device = bootFile.IndexOf(':');
            if (device >= 0) bootFile = bootFile.Substring(device + 1);
            bootFile = bootFile.TrimStart('\\', '/').Trim();

            // An executable inside a sub-folder cannot be expressed as an ID.
            if (bootFile.IndexOfAny(new[] { '\\', '/' }) < 0 && IsUsableGameId(bootFile))
                return bootFile.ToUpperInvariant();
        }

        // Fallback: a serial-shaped string anywhere in the file
        var match = Regex.Match(cnfText, @"([A-Z]{4}[_-]\d{3}\.\d{2})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// True for IDs in the classic serial layout (SLUS_202.65) that OPL
    /// recognises as the prefix of an "ID.Name.iso" file name.
    /// </summary>
    public static bool IsStandardSerial(string? id)
    {
        return id != null && Regex.IsMatch(id, @"^[A-Z]{4}_\d{3}\.\d{2}$", RegexOptions.IgnoreCase);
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

    /// <summary>
    /// Guesses whether an image is a CD or a DVD. PS2 DVDs are ISO9660/UDF
    /// bridge discs, PS2 CDs are plain ISO9660, so a UDF volume recognition
    /// sequence means DVD. Without one, size decides: nothing larger than a
    /// CD can be a CD.
    /// </summary>
    public static Models.MediaType DetectMediaType(string isoPath)
    {
        // Above this sector count nothing is a CD (the cut-off PCSX2 uses too).
        const long MaxCdSize = 452_849L * SectorSize;

        long length = new FileInfo(isoPath).Length;
        if (length > MaxCdSize)
            return Models.MediaType.DVD;

        return HasUdfDescriptors(isoPath) ? Models.MediaType.DVD : Models.MediaType.CD;
    }

    private static bool HasUdfDescriptors(string isoPath)
    {
        try
        {
            using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var sector = new byte[SectorSize];

            // The volume recognition sequence starts at sector 16; the UDF
            // markers (BEA01 / NSR0x / TEA01) follow the ISO9660 descriptors.
            for (int lba = PvdSector; lba <= 64; lba++)
            {
                fs.Seek((long)lba * SectorSize, SeekOrigin.Begin);
                if (fs.Read(sector, 0, SectorSize) < 6) break;

                string id = Encoding.ASCII.GetString(sector, 1, 5);
                if (id is "BEA01" or "NSR02" or "NSR03" or "TEA01")
                    return true;
                if (id != "CD001")
                    break; // end of the recognition sequence
            }
        }
        catch { }
        return false;
    }
}
