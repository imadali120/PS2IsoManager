using System.IO;

namespace PS2IsoManager.Services;

public static class IsoSplitterService
{
    public const long DefaultChunkSize = 1_073_741_824; // 1 GiB
    public const long Fat32MaxFileSize = 4_294_967_295; // 4 GiB - 1
    private const int BufferSize = 4 * 1024 * 1024; // 4 MiB

    public static string SanitizeFileName(string name, string fallback)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            cleaned[i] = Array.IndexOf(invalid, name[i]) >= 0 ? '_' : name[i];
        }

        string result = new string(cleaned).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }

    public static string BuildIsoFileName(string gameId, string displayName)
    {
        string safeName = SanitizeFileName(displayName, gameId);
        return $"{gameId}.{safeName}.iso";
    }

    public static string GetMediaFolder(Models.MediaType mediaType) =>
        mediaType == Models.MediaType.CD ? "CD" : "DVD";

    public static string GetIsoPath(string rootDir, string isoFileName, Models.MediaType mediaType) =>
        Path.Combine(rootDir, GetMediaFolder(mediaType), isoFileName);

    public static string[] GetChunkPaths(string rootDir, string gameName, string gameId, byte chunkCount)
    {
        string crcHex = OplCrc32.ComputeHex(gameName);
        var paths = new string[chunkCount];
        for (int i = 0; i < chunkCount; i++)
        {
            paths[i] = Path.Combine(rootDir, $"ul.{crcHex}.{gameId}.{i:X2}");
        }
        return paths;
    }

    public static async Task<byte> SplitAsync(
        string isoPath,
        string outputDir,
        string gameName,
        string gameId,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<string>? statusProgress = null,
        long chunkSizeBytes = DefaultChunkSize)
    {
        if (chunkSizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSizeBytes));

        Directory.CreateDirectory(outputDir);

        string crcHex = OplCrc32.ComputeHex(gameName);
        var fi = new FileInfo(isoPath);
        long totalSize = fi.Length;
        byte chunkCount = (byte)Math.Max(1, Math.Ceiling((double)totalSize / chunkSizeBytes));

        var chunkPaths = new string[chunkCount];
        var createdPaths = new List<string>(chunkCount);

        try
        {
            // Phase 1: Pre-allocate ALL chunk files before writing any data.
            // This lets FAT32 find contiguous space for each file and avoids
            // fragmentation from interleaved allocations.
            statusProgress?.Report($"Allocating {chunkCount} chunk(s) on disk...");
            for (int part = 0; part < chunkCount; part++)
            {
                ct.ThrowIfCancellationRequested();

                string chunkName = $"ul.{crcHex}.{gameId}.{part:X2}";
                chunkPaths[part] = Path.Combine(outputDir, chunkName);
                createdPaths.Add(chunkPaths[part]);

                long thisChunkSize = Math.Min(chunkSizeBytes, Math.Max(0, totalSize - (long)part * chunkSizeBytes));
                using var prealloc = new FileStream(chunkPaths[part], FileMode.Create, FileAccess.Write, FileShare.None);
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

                long thisChunkSize = Math.Min(chunkSizeBytes, totalSize - totalBytesRead);

                using var output = new FileStream(chunkPaths[part], FileMode.Open, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);

                long bytesRemaining = thisChunkSize;
                while (bytesRemaining > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(buffer.Length, bytesRemaining);
                    int bytesRead = await input.ReadAsync(buffer.AsMemory(0, toRead), ct);
                    if (bytesRead == 0) break;

                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);

                    totalBytesRead += bytesRead;
                    bytesRemaining -= bytesRead;

                    if (totalSize > 0)
                        progress?.Report((double)totalBytesRead / totalSize);
                }
            }

            if (totalSize == 0)
                progress?.Report(1.0);

            return chunkCount;
        }
        catch
        {
            foreach (string created in createdPaths)
            {
                TryDeleteFile(created);
            }
            throw;
        }
    }

    public static async Task<string> CopyIsoAsync(
        string isoPath,
        string targetRoot,
        string displayName,
        string gameId,
        Models.MediaType mediaType,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<string>? statusProgress = null)
    {
        string folder = GetMediaFolder(mediaType);
        string targetDir = Path.Combine(targetRoot, folder);
        Directory.CreateDirectory(targetDir);

        string isoFileName = BuildIsoFileName(gameId, displayName);
        string targetPath = Path.Combine(targetDir, isoFileName);

        var fi = new FileInfo(isoPath);
        long totalSize = fi.Length;

        statusProgress?.Report($"Copying to /{folder}...");

        var buffer = new byte[BufferSize];
        long totalBytesRead = 0;

        try
        {
            using var input = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
            using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan);

            // Pre-allocate to reduce fragmentation
            output.SetLength(totalSize);

            while (totalBytesRead < totalSize)
            {
                ct.ThrowIfCancellationRequested();

                int bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (bytesRead == 0) break;

                await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                totalBytesRead += bytesRead;
                if (totalSize > 0)
                    progress?.Report((double)totalBytesRead / totalSize);
            }

            if (totalSize == 0)
                progress?.Report(1.0);

            return isoFileName;
        }
        catch
        {
            TryDeleteFile(targetPath);
            throw;
        }
    }

    public static void DeleteIso(string rootDir, string isoFileName, Models.MediaType mediaType)
    {
        string path = GetIsoPath(rootDir, isoFileName, mediaType);
        TryDeleteFile(path);
    }

    public static void RenameIso(string rootDir, string oldFileName, string newFileName, Models.MediaType mediaType)
    {
        string oldPath = GetIsoPath(rootDir, oldFileName, mediaType);
        string newPath = GetIsoPath(rootDir, newFileName, mediaType);
        if (File.Exists(oldPath) && !oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase))
            File.Move(oldPath, newPath);
    }

    public static void DeleteChunks(string rootDir, string gameName, string gameId, byte chunkCount)
    {
        foreach (string chunkPath in GetChunkPaths(rootDir, gameName, gameId, chunkCount))
        {
            TryDeleteFile(chunkPath);
        }
    }

    public static void RenameChunks(string rootDir, string oldName, string newName, string gameId, byte chunkCount)
    {
        string[] oldChunks = GetChunkPaths(rootDir, oldName, gameId, chunkCount);
        string[] newChunks = GetChunkPaths(rootDir, newName, gameId, chunkCount);

        for (int i = 0; i < chunkCount; i++)
        {
            if (File.Exists(oldChunks[i]) && !oldChunks[i].Equals(newChunks[i], StringComparison.OrdinalIgnoreCase))
                File.Move(oldChunks[i], newChunks[i]);
        }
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
