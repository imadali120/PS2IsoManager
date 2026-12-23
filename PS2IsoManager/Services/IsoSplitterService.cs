using System.IO;

namespace PS2IsoManager.Services;

public static class IsoSplitterService
{
    private const long ChunkSize = 1_073_741_824; // 1 GiB
    private const int BufferSize = 4 * 1024 * 1024; // 4 MiB

    public static string ChunkFileName(string gameName, string gameId, int part)
    {
        return $"ul.{OplCrc32.ComputeHex(gameName)}.{gameId}.{part:X2}";
    }

    public static async Task<byte> SplitAsync(
        string isoPath,
        string outputDir,
        string gameName,
        string gameId,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<string>? statusProgress = null)
    {
        var fi = new FileInfo(isoPath);
        long totalSize = fi.Length;
        if (totalSize == 0)
            throw new IOException("The ISO file is empty.");

        long chunks = (totalSize + ChunkSize - 1) / ChunkSize;
        if (chunks > byte.MaxValue)
            throw new IOException("The ISO file is too large for the USBExtreme format.");
        byte chunkCount = (byte)chunks;

        var chunkPaths = new string[chunkCount];
        for (int part = 0; part < chunkCount; part++)
        {
            chunkPaths[part] = Path.Combine(outputDir, ChunkFileName(gameName, gameId, part));

            // Never overwrite (or later clean up) files this run did not create.
            if (File.Exists(chunkPaths[part]))
                throw new IOException(
                    $"\"{Path.GetFileName(chunkPaths[part])}\" already exists in the target folder. " +
                    "It belongs to another game with the same name and ID, or is left over from an earlier attempt. " +
                    "Use a different name or remove the old files first.");
        }

        var created = new List<string>();
        try
        {
            // Phase 1: Pre-allocate ALL chunk files before writing any data.
            // This lets FAT32 find contiguous space for each file and avoids
            // fragmentation from interleaved allocations.
            statusProgress?.Report($"Allocating {chunkCount} chunk(s) on disk...");
            for (int part = 0; part < chunkCount; part++)
            {
                ct.ThrowIfCancellationRequested();

                long thisChunkSize = Math.Min(ChunkSize, totalSize - (long)part * ChunkSize);
                using var prealloc = new FileStream(chunkPaths[part], FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created.Add(chunkPaths[part]);
                prealloc.SetLength(thisChunkSize);
            }
            statusProgress?.Report("Writing data...");

            // Phase 2: Write data into the pre-allocated files
            var buffer = new byte[BufferSize];
            long totalBytesRead = 0;

            using var input = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);

            for (int part = 0; part < chunkCount; part++)
            {
                ct.ThrowIfCancellationRequested();

                long chunkSize = Math.Min(ChunkSize, totalSize - totalBytesRead);

                using var output = new FileStream(chunkPaths[part], FileMode.Open, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);

                long bytesRemaining = chunkSize;
                while (bytesRemaining > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(buffer.Length, bytesRemaining);
                    int bytesRead = await input.ReadAsync(buffer.AsMemory(0, toRead), ct);
                    if (bytesRead == 0)
                        throw new EndOfStreamException("The ISO file ended unexpectedly while it was being read.");

                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);

                    totalBytesRead += bytesRead;
                    bytesRemaining -= bytesRead;

                    progress?.Report((double)totalBytesRead / totalSize);
                }
            }

            return chunkCount;
        }
        catch
        {
            // Cancelled or failed: remove the chunks this run created, and
            // only those.
            foreach (string chunkPath in created)
                TryDelete(chunkPath);
            throw;
        }
    }

    /// <summary>
    /// File name for a direct ISO. OPL only treats "ID.Name.iso" as ID + title
    /// when the ID has the classic serial layout (SLUS_202.65); any other
    /// prefix would simply become part of the title. So non-standard or
    /// unknown IDs get a plain "Name.iso", and OPL reads the ID from the disc.
    /// </summary>
    public static string BuildIsoFileName(string gameId, string displayName)
    {
        string safeName = SanitizeFileNamePart(displayName);
        return Iso9660Reader.IsStandardSerial(gameId) ? $"{gameId.ToUpperInvariant()}.{safeName}.iso" : $"{safeName}.iso";
    }

    public static string SanitizeFileNamePart(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string result = new string(chars).Trim().TrimEnd('.');
        return result.Length == 0 ? "Game" : result;
    }

    public static async Task<string> CopyIsoAsync(
        string isoPath,
        string usbRoot,
        string displayName,
        string gameId,
        Models.MediaType mediaType,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<string>? statusProgress = null)
    {
        string folder = mediaType == Models.MediaType.CD ? "CD" : "DVD";
        string targetDir = Path.Combine(usbRoot, folder);
        Directory.CreateDirectory(targetDir);

        string isoFileName = BuildIsoFileName(gameId, displayName);
        string targetPath = Path.Combine(targetDir, isoFileName);

        if (string.Equals(Path.GetFullPath(isoPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            return isoFileName; // already in place under the right name

        if (File.Exists(targetPath))
            throw new IOException($"A file named \"{isoFileName}\" already exists in the {folder} folder.");

        bool createdTarget = false;

        var fi = new FileInfo(isoPath);
        long totalSize = fi.Length;

        statusProgress?.Report($"Copying to /{folder}...");

        var buffer = new byte[BufferSize];
        long totalBytesRead = 0;

        try
        {
            using var input = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);
            createdTarget = true;

            // Pre-allocate to reduce fragmentation
            output.SetLength(totalSize);

            while (totalBytesRead < totalSize)
            {
                ct.ThrowIfCancellationRequested();

                int bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (bytesRead == 0)
                    throw new EndOfStreamException("The ISO file ended unexpectedly while it was being read.");

                await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                totalBytesRead += bytesRead;
                progress?.Report((double)totalBytesRead / totalSize);
            }
        }
        catch
        {
            // Cancelled or failed: never leave a half-written ISO behind
            // (but only remove the file if this run created it).
            if (createdTarget)
                TryDelete(targetPath);
            throw;
        }

        return isoFileName;
    }

    public static void DeleteIso(string usbRoot, string isoFileName, Models.MediaType mediaType)
    {
        string folder = mediaType == Models.MediaType.CD ? "CD" : "DVD";
        string path = Path.Combine(usbRoot, folder, isoFileName);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static void RenameIso(string usbRoot, string oldFileName, string newFileName, Models.MediaType mediaType)
    {
        string folder = mediaType == Models.MediaType.CD ? "CD" : "DVD";
        string oldPath = Path.Combine(usbRoot, folder, oldFileName);
        string newPath = Path.Combine(usbRoot, folder, newFileName);
        if (!File.Exists(oldPath))
            throw new FileNotFoundException($"\"{oldFileName}\" no longer exists in the {folder} folder.");
        if (!string.Equals(oldFileName, newFileName, StringComparison.OrdinalIgnoreCase) && File.Exists(newPath))
            throw new IOException($"A file named \"{newFileName}\" already exists in the {folder} folder.");
        File.Move(oldPath, newPath);
    }

    public static void DeleteChunks(string outputDir, string gameName, string gameId, byte chunkCount)
    {
        for (int i = 0; i < chunkCount; i++)
        {
            string chunkPath = Path.Combine(outputDir, ChunkFileName(gameName, gameId, i));
            if (File.Exists(chunkPath))
                File.Delete(chunkPath);
        }
    }

    public static void RenameChunks(string outputDir, string oldName, string newName, string gameId, byte chunkCount)
    {
        if (OplCrc32.Compute(oldName) == OplCrc32.Compute(newName))
            return; // same chunk file names, nothing to move

        // Refuse up front rather than fail half way through the set.
        for (int i = 0; i < chunkCount; i++)
        {
            string source = Path.Combine(outputDir, ChunkFileName(oldName, gameId, i));
            if (!File.Exists(source))
                throw new FileNotFoundException($"Cannot rename: part \"{Path.GetFileName(source)}\" is missing.");

            string target = Path.Combine(outputDir, ChunkFileName(newName, gameId, i));
            if (File.Exists(target))
                throw new IOException($"Cannot rename: \"{Path.GetFileName(target)}\" already exists.");
        }

        int moved = 0;
        try
        {
            for (; moved < chunkCount; moved++)
            {
                string oldChunk = Path.Combine(outputDir, ChunkFileName(oldName, gameId, moved));
                string newChunk = Path.Combine(outputDir, ChunkFileName(newName, gameId, moved));
                File.Move(oldChunk, newChunk);
            }
        }
        catch
        {
            // Put back the chunks that were already moved so the game still
            // matches its ul.cfg entry.
            for (int i = 0; i < moved; i++)
            {
                try
                {
                    string oldChunk = Path.Combine(outputDir, ChunkFileName(oldName, gameId, i));
                    string newChunk = Path.Combine(outputDir, ChunkFileName(newName, gameId, i));
                    if (File.Exists(newChunk))
                        File.Move(newChunk, oldChunk);
                }
                catch { }
            }
            throw;
        }
    }

    /// <summary>Free bytes on the volume holding <paramref name="path"/>, or null if unknown.</summary>
    public static long? GetFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null; // network share etc.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
