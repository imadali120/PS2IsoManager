using System.IO;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

internal static class LibraryTransfer
{
    public static void CopyGame(string source, string destination, GameEntry game,
        IProgress<TransferProgress> progress, CancellationToken cancellationToken, bool move = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose two different OPL folders.");
        if (!Directory.Exists(source) || !Directory.Exists(destination))
            throw new IOException("Both OPL folders must be available.");

        bool isUl = game.Source == GameSource.UlCfg;
        bool splitIso = !isUl && string.Equals(IsoSplitterService.GetFileSystem(destination),
            "FAT32", StringComparison.OrdinalIgnoreCase);
        string sourceCfg = Path.Combine(source, "ul.cfg");
        string destinationCfg = Path.Combine(destination, "ul.cfg");
        bool Matches(GameEntry entry) => entry.DisplayName == game.DisplayName &&
            string.Equals(entry.GameId, game.GameId, StringComparison.OrdinalIgnoreCase);
        string[] gameFiles;
        if (isUl)
        {
            if (game.ChunkCount == 0 || !Iso9660Reader.IsStandardSerial(game.GameId) ||
                UlCfgService.HasPartialRecord(sourceCfg) || UlCfgService.HasPartialRecord(destinationCfg) ||
                UlCfgService.ReadAll(sourceCfg).Count(e => Matches(e) && e.ChunkCount == game.ChunkCount && e.Media == game.Media) != 1 ||
                UlCfgService.ReadAll(destinationCfg).Any(Matches))
                throw new IOException($"Cannot transfer the UL entry for {game.DisplayName}. Check both libraries for damaged or duplicate entries.");
            gameFiles = IsoSplitterService.ChunkPaths(source, game.DisplayName, game.GameId, game.ChunkCount);
        }
        else
        {
            if (string.IsNullOrEmpty(game.IsoFileName) || Path.GetFileName(game.IsoFileName) != game.IsoFileName)
                throw new IOException($"Invalid ISO filename for {game.DisplayName}.");
            gameFiles = new[] { Path.Combine(source, IsoSplitterService.FolderFor(game.Media), game.IsoFileName) };
        }

        GameEntry? splitEntry = null;
        if (splitIso)
        {
            if (!Iso9660Reader.IsStandardSerial(game.GameId))
                throw new IOException($"{game.DisplayName} needs a valid game ID before it can be copied as UL.");
            if (!File.Exists(gameFiles[0])) throw new FileNotFoundException("The source ISO is missing.", gameFiles[0]);
            splitEntry = new GameEntry
            {
                DisplayName = GameTitleDatabase.Fit(game.DisplayName, Iso9660Reader.MaxUlNameLength),
                GameId = game.GameId.ToUpperInvariant(),
                Media = game.Media
            };
            if (UlCfgService.HasPartialRecord(destinationCfg) || UlCfgService.ReadAll(destinationCfg).Any(entry =>
                entry.GameId.Equals(splitEntry.GameId, StringComparison.OrdinalIgnoreCase) &&
                OplCrc32.Compute(entry.DisplayName) == OplCrc32.Compute(splitEntry.DisplayName)))
                throw new IOException($"Cannot add the UL entry for {game.DisplayName}. Check the receiving library for damaged or duplicate entries.");
        }

        var files = (splitIso ? Array.Empty<string>() : gameFiles)
            .Select(path => (From: path, To: Path.Combine(destination, Path.GetRelativePath(source, path)))).ToList();
        foreach (var file in files)
        {
            if (!File.Exists(file.From)) throw new IOException($"Missing game file: {file.From}");
            if (File.Exists(file.To)) throw new IOException($"A game file already exists: {file.To}");
        }

        string artFolder = Path.Combine(source, "ART");
        var sourceArtwork = new List<string>();
        if (!string.IsNullOrWhiteSpace(game.GameId) && Directory.Exists(artFolder))
        {
            foreach (string art in Directory.EnumerateFiles(artFolder))
            {
                string name = Path.GetFileName(art);
                if (!name.StartsWith(game.GameId + "_", StringComparison.OrdinalIgnoreCase)) continue;
                sourceArtwork.Add(art);
                string target = Path.Combine(destination, "ART", name);
                if (File.Exists(target))
                {
                    if (!File.ReadAllBytes(art).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                        throw new IOException($"Different artwork already exists: {target}");
                }
                else
                    files.Add((art, target));
            }
        }

        var created = new List<string>();
        long totalBytes = gameFiles.Sum(path => new FileInfo(path).Length);
        long copiedBytes = 0;
        var buffer = new byte[1024 * 1024];
        try
        {
            if (splitEntry != null)
            {
                splitEntry.ChunkCount = IsoSplitterService.SplitAsync(gameFiles[0], destination,
                    splitEntry.DisplayName, splitEntry.GameId, progress, cancellationToken).GetAwaiter().GetResult();
                created.AddRange(IsoSplitterService.ChunkPaths(destination, splitEntry.DisplayName,
                    splitEntry.GameId, splitEntry.ChunkCount));
            }

            int gameFileCount = splitIso ? 0 : gameFiles.Length;
            int fileIndex = 0;
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool isGameFile = fileIndex++ < gameFileCount;
                if (!isGameFile)
                    progress.Report(new TransferProgress(TransferPhase.Finishing, totalBytes, totalBytes));
                Directory.CreateDirectory(Path.GetDirectoryName(file.To)!);
                using var input = File.OpenRead(file.From);
                using var output = new FileStream(file.To, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created.Add(file.To);
                int count;
                while ((count = input.Read(buffer)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                    if (isGameFile)
                    {
                        copiedBytes += count;
                        progress.Report(new TransferProgress(TransferPhase.Writing, copiedBytes, totalBytes,
                            fileIndex, gameFileCount));
                    }
                }
                output.Flush(flushToDisk: true);
            }
            progress.Report(new TransferProgress(TransferPhase.Finishing, totalBytes, totalBytes));
            cancellationToken.ThrowIfCancellationRequested();
            if (splitEntry != null) UlCfgService.AppendEntry(destinationCfg, splitEntry);
            else if (isUl) UlCfgService.AppendEntry(destinationCfg, game);
        }
        catch
        {
            foreach (string path in created)
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }

        if (move)
        {
            try
            {
                DeleteGame(source, game);
                if (sourceArtwork.Count > 0 && !LibraryScanner.Scan(source).Any(entry =>
                    entry.GameId.Equals(game.GameId, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (string art in sourceArtwork) File.Delete(art);
                }
            }
            catch (Exception ex)
            {
                throw new IOException($"{game.DisplayName} was copied, but the original could not be fully removed. {ex.Message}", ex);
            }
        }
    }

    internal static void DeleteGame(string path, GameEntry game)
    {
        if (game.Source == GameSource.Iso)
        {
            if (string.IsNullOrEmpty(game.IsoFileName) || Path.GetFileName(game.IsoFileName) != game.IsoFileName)
                throw new IOException("Invalid ISO filename.");
            IsoSplitterService.DeleteIso(path, game.IsoFileName, game.Media);
            return;
        }

        string config = Path.Combine(path, "ul.cfg");
        if (!Iso9660Reader.IsStandardSerial(game.GameId) || UlCfgService.HasPartialRecord(config) ||
            UlCfgService.ReadAll(config).Count(entry =>
                entry.GameId.Equals(game.GameId, StringComparison.OrdinalIgnoreCase) &&
                OplCrc32.Compute(entry.DisplayName) == OplCrc32.Compute(game.DisplayName)) != 1 ||
            !UlCfgService.DeleteEntry(config, game.GameId, game.DisplayName))
            throw new IOException($"Could not safely remove the UL entry for {game.DisplayName}.");
        IsoSplitterService.DeleteChunks(path, game.DisplayName, game.GameId, game.ChunkCount);
    }
}
