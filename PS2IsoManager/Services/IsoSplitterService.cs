using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

public static class IsoSplitterService
{
    public const long ChunkSize = 1_073_741_824; // 1 GiB
    public const long Fat32MaxFileSize = 4_294_967_295; // 4 GiB - 1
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
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        bool verify = false,
        Action<byte[]>? onHash = null)
    {
        // The source stays open (and closed to writers) from the moment its
        // length is read, so what gets copied and verified is the whole file.
        using var input = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
        long totalSize = input.Length;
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
        var outputs = new FileStream?[chunkCount];
        try
        {
            // Phase 1: reserve the space for ALL parts before writing any
            // data, so each file gets one unbroken run of the drive.
            //
            // The files stay open until their data is written. On FAT32,
            // closing a file that was only sized makes Windows fill it with
            // zeros first, which used to write every game twice.
            for (int part = 0; part < chunkCount; part++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new TransferProgress(TransferPhase.Allocating, 0, totalSize, part + 1, chunkCount));

                long thisChunkSize = Math.Min(ChunkSize, totalSize - (long)part * ChunkSize);
                outputs[part] = new FileStream(chunkPaths[part], FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
                created.Add(chunkPaths[part]);
                outputs[part]!.SetLength(thisChunkSize);
            }

            // Phase 2: write the data into the reserved files
            var buffer = new byte[BufferSize];
            long totalBytesRead = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            for (int part = 0; part < chunkCount; part++)
            {
                ct.ThrowIfCancellationRequested();

                long chunkSize = Math.Min(ChunkSize, totalSize - totalBytesRead);
                var output = outputs[part]!;

                long bytesRemaining = chunkSize;
                while (bytesRemaining > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    int toRead = (int)Math.Min(buffer.Length, bytesRemaining);
                    int bytesRead = await input.ReadAsync(buffer.AsMemory(0, toRead), ct);
                    if (bytesRead == 0)
                        throw new EndOfStreamException("The ISO file ended unexpectedly while it was being read.");

                    hash.AppendData(buffer, 0, bytesRead);
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);

                    totalBytesRead += bytesRead;
                    bytesRemaining -= bytesRead;

                    progress?.Report(new TransferProgress(TransferPhase.Writing, totalBytesRead, totalSize, part + 1, chunkCount));
                }

                // Make sure the data has really left for the drive before
                // the game is reported as done.
                output.Flush(flushToDisk: true);
                output.Dispose();
                outputs[part] = null;
            }

            if (input.Length != totalSize || await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
                throw new IOException("The ISO file changed while it was being read.");

            // The checksum of what was read from the source. A caller that
            // throws here stops the transfer and has it cleaned up.
            byte[] digest = hash.GetHashAndReset();
            onHash?.Invoke(digest);
            if (verify)
                await VerifyAsync(chunkPaths, digest, totalSize, progress, ct);

            return chunkCount;
        }
        catch
        {
            // Cancelled or failed: remove the chunks this run created, and
            // only those.
            foreach (var open in outputs)
            {
                if (open == null) continue;
                Truncate(open);
                open.Dispose();
            }
            foreach (string chunkPath in created)
                TryDelete(chunkPath);
            throw;
        }
    }

    /// <summary>
    /// Empties a file that is about to be thrown away, so closing it does not
    /// first fill the unwritten rest with zeros (minutes on a slow FAT32 stick).
    /// </summary>
    private static void Truncate(FileStream stream)
    {
        try { stream.SetLength(0); } catch { }
    }

    /// <summary>
    /// Joins the parts of a UL game back into one ISO file. The target must
    /// not exist; it is removed again if the join is cancelled or fails.
    /// </summary>
    public static async Task JoinAsync(
        IReadOnlyList<string> chunkPaths,
        string targetPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        bool verify = false,
        Action<byte[]>? onHash = null)
    {
        if (chunkPaths.Count == 0)
            throw new IOException("The game has no parts to join.");

        long totalSize = 0;
        foreach (string chunkPath in chunkPaths)
        {
            var fi = new FileInfo(chunkPath);
            if (!fi.Exists)
                throw new FileNotFoundException($"Part \"{Path.GetFileName(chunkPath)}\" is missing.");
            totalSize += fi.Length;
        }

        if (File.Exists(targetPath))
            throw new IOException($"A file named \"{Path.GetFileName(targetPath)}\" already exists.");

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        bool createdTarget = false;
        try
        {
            var buffer = new byte[BufferSize];
            long done = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            using (var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                createdTarget = true;
                progress?.Report(new TransferProgress(TransferPhase.Allocating, 0, totalSize, 1, 1));
                output.SetLength(totalSize);

                try
                {
                    for (int part = 0; part < chunkPaths.Count; part++)
                    {
                        using var input = new FileStream(chunkPaths[part], FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            int bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                            if (bytesRead == 0) break;

                            hash.AppendData(buffer, 0, bytesRead);
                            await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                            done += bytesRead;
                            progress?.Report(new TransferProgress(TransferPhase.Writing, done, totalSize, part + 1, chunkPaths.Count));
                        }
                    }

                    if (done != totalSize)
                        throw new IOException("The parts changed size while they were being joined.");
                }
                catch
                {
                    Truncate(output);
                    throw;
                }
                output.Flush(flushToDisk: true);
            }

            byte[] digest = hash.GetHashAndReset();
            onHash?.Invoke(digest);
            if (verify)
                await VerifyAsync(new[] { targetPath }, digest, totalSize, progress, ct);
        }
        catch
        {
            if (createdTarget)
                TryDelete(targetPath);
            throw;
        }
    }

    /// <summary>
    /// Reads the written files back from the drive and compares their SHA-256
    /// with what was read from the source.
    /// </summary>
    private static async Task VerifyAsync(
        IReadOnlyList<string> writtenPaths,
        byte[] expectedHash,
        long totalSize,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var (hash, bytes) = await HashFilesAsync(writtenPaths, totalSize, TransferPhase.Verifying, progress, ct);
        if (bytes != totalSize || !hash.AsSpan().SequenceEqual(expectedHash))
            throw new IOException(
                "Verification failed: the data on the target drive does not match the source. " +
                "The drive or its connection may be faulty. Nothing was added.");
    }

    /// <summary>
    /// SHA-256 over the given files, read in order as one stream. For a UL
    /// game that is the checksum of the original ISO. The read bypasses the
    /// Windows file cache where possible.
    /// </summary>
    public static Task<(byte[] Hash, long Bytes)> HashFilesAsync(
        IReadOnlyList<string> paths,
        long totalSize,
        TransferPhase phase,
        IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            const int Alignment = 4096;
            const FileOptions NoBuffering = (FileOptions)0x20000000;

            // Unbuffered reads need a sector-aligned buffer.
            byte[] pinned = GC.AllocateUninitializedArray<byte>(BufferSize + Alignment, pinned: true);
            long address = Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0).ToInt64();
            int start = (int)((Alignment - address % Alignment) % Alignment);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;

            for (int i = 0; i < paths.Count; i++)
            {
                SafeFileHandle handle;
                try
                {
                    handle = File.OpenHandle(paths[i], FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering | FileOptions.SequentialScan);
                }
                catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or ArgumentException or NotSupportedException)
                {
                    handle = File.OpenHandle(paths[i], FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
                }

                using (handle)
                {
                    long offset = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int bytesRead = RandomAccess.Read(handle, pinned.AsSpan(start, BufferSize), offset);
                        if (bytesRead == 0) break;

                        hash.AppendData(pinned, start, bytesRead);
                        offset += bytesRead;
                        done += bytesRead;
                        progress?.Report(new TransferProgress(phase, done, totalSize, i + 1, paths.Count));
                    }
                }
            }

            return (hash.GetHashAndReset(), done);
        }, ct);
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
        // Keep titles readable: "Grand Theft Auto: San Andreas" becomes
        // "Grand Theft Auto - San Andreas" rather than "Grand Theft Auto_ San Andreas".
        string cleaned = name.Replace(": ", " - ").Replace(':', '-')
                             .Replace('/', '-').Replace('\\', '-').Replace('|', '-')
                             .Replace('"', '\'').Replace("?", "").Replace("*", "")
                             .Replace('<', '(').Replace('>', ')');

        var invalid = Path.GetInvalidFileNameChars();
        var chars = cleaned.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string result = new string(chars).Trim().TrimEnd('.');
        return result.Length == 0 ? "Game" : result;
    }

    public static async Task<string> CopyIsoAsync(
        string isoPath,
        string usbRoot,
        string displayName,
        string gameId,
        MediaType mediaType,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default,
        bool verify = false,
        Action<byte[]>? onHash = null)
    {
        string folder = FolderFor(mediaType);
        string targetDir = Path.Combine(usbRoot, folder);
        Directory.CreateDirectory(targetDir);

        string isoFileName = BuildIsoFileName(gameId, displayName);
        string targetPath = Path.Combine(targetDir, isoFileName);

        if (string.Equals(Path.GetFullPath(isoPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            return isoFileName; // already in place under the right name

        if (File.Exists(targetPath))
            throw new IOException($"A file named \"{isoFileName}\" already exists in the {folder} folder.");

        long totalSize = new FileInfo(isoPath).Length;
        bool createdTarget = false;

        try
        {
            var buffer = new byte[BufferSize];
            long totalBytesRead = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            using (var input = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            using (var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                createdTarget = true;

                // Pre-allocate to reduce fragmentation
                progress?.Report(new TransferProgress(TransferPhase.Allocating, 0, totalSize, 1, 1));
                output.SetLength(totalSize);

                try
                {
                    while (totalBytesRead < totalSize)
                    {
                        ct.ThrowIfCancellationRequested();

                        int bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                        if (bytesRead == 0)
                            throw new EndOfStreamException("The ISO file ended unexpectedly while it was being read.");

                        hash.AppendData(buffer, 0, bytesRead);
                        await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                        totalBytesRead += bytesRead;
                        progress?.Report(new TransferProgress(TransferPhase.Writing, totalBytesRead, totalSize, 1, 1));
                    }
                }
                catch
                {
                    Truncate(output);
                    throw;
                }

                output.Flush(flushToDisk: true);
            }

            byte[] digest = hash.GetHashAndReset();
            onHash?.Invoke(digest);
            if (verify)
                await VerifyAsync(new[] { targetPath }, digest, totalSize, progress, ct);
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

    public static string FolderFor(MediaType mediaType) => mediaType == MediaType.CD ? "CD" : "DVD";

    public static string[] ChunkPaths(string outputDir, string gameName, string gameId, int chunkCount)
    {
        var paths = new string[chunkCount];
        for (int i = 0; i < chunkCount; i++)
            paths[i] = Path.Combine(outputDir, ChunkFileName(gameName, gameId, i));
        return paths;
    }

    public static void DeleteIso(string usbRoot, string isoFileName, MediaType mediaType)
    {
        string folder = mediaType == MediaType.CD ? "CD" : "DVD";
        string path = Path.Combine(usbRoot, folder, isoFileName);
        if (File.Exists(path))
            File.Delete(path);
    }

    public static void RenameIso(string usbRoot, string oldFileName, string newFileName, MediaType mediaType)
    {
        string folder = mediaType == MediaType.CD ? "CD" : "DVD";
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

    /// <summary>File system of the volume holding <paramref name="path"/> ("FAT32", "exFAT", "NTFS"...), or null if unknown.</summary>
    public static string? GetFileSystem(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            return new DriveInfo(root).DriveFormat;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Largest single file the target can hold. FAT32 (and anything unknown,
    /// to stay on the safe side) is limited to 4 GiB - 1; exFAT and NTFS are not.
    /// </summary>
    public static long GetMaxFileSize(string path)
    {
        string? fs = GetFileSystem(path);
        bool large = fs != null && (fs.Equals("exFAT", StringComparison.OrdinalIgnoreCase) || fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase));
        return large ? long.MaxValue : Fat32MaxFileSize;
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
