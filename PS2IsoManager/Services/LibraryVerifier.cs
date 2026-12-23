using System.IO;
using System.Text.RegularExpressions;
using PS2IsoManager.Models;

namespace PS2IsoManager.Services;

public enum IssueSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>One problem found on the drive, with an optional repair.</summary>
public class LibraryIssue
{
    public IssueSeverity Severity { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;

    /// <summary>What the repair does, or null when nothing can be done automatically.</summary>
    public string? RepairText { get; init; }

    /// <summary>True when the repair deletes game data and should not be pre-selected.</summary>
    public bool RepairDeletesData { get; init; }

    public Action? Repair { get; init; }

    public bool CanRepair => Repair != null;
}

/// <summary>
/// Checks that ul.cfg and the files on the drive agree, the way OPL needs
/// them to, and offers repairs.
/// </summary>
public static class LibraryVerifier
{
    private static readonly Regex ChunkNameRegex =
        new(@"^ul\.([0-9A-F]{8})\.(.+)\.([0-9A-F]{2})$", RegexOptions.IgnoreCase);

    private sealed class ChunkGroup
    {
        public string Crc = string.Empty;
        public string GameId = string.Empty;
        public SortedDictionary<int, FileInfo> Parts = new();
        public bool Claimed;
        public bool Ambiguous;

        public long TotalBytes => Parts.Values.Sum(f => f.Length);

        /// <summary>True when every part but the last is 1 GiB and the last holds data.</summary>
        public bool HasValidSizes => IsContiguous
            && Parts.Values.Last().Length > 0 && Parts.Values.Last().Length <= IsoSplitterService.ChunkSize
            && Parts.Values.Take(Parts.Count - 1).All(f => f.Length == IsoSplitterService.ChunkSize);
        public bool IsContiguous => Parts.Count > 0 && Parts.Keys.First() == 0 && Parts.Keys.Last() == Parts.Count - 1;
    }

    public static List<LibraryIssue> Scan(string usbPath, CancellationToken ct = default)
    {
        var issues = new List<LibraryIssue>();
        string ulCfgPath = Path.Combine(usbPath, "ul.cfg");

        // --- ul.cfg itself ---------------------------------------------
        if (UlCfgService.HasPartialRecord(ulCfgPath))
        {
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Error,
                Title = "ul.cfg is damaged",
                Detail = "The file does not end on a complete record. Games added after the damage may not show up in OPL.",
                RepairText = "Remove the incomplete record (a backup is kept as ul.cfg.bak)",
                Repair = () => { UlCfgService.Backup(ulCfgPath); UlCfgService.TrimPartialRecord(ulCfgPath); }
            });
        }

        string tempCfg = ulCfgPath + ".tmp";
        if (File.Exists(tempCfg))
        {
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Info,
                Title = "Leftover temporary file",
                Detail = "ul.cfg.tmp was left behind by an interrupted save.",
                RepairText = "Delete ul.cfg.tmp",
                Repair = () => File.Delete(tempCfg)
            });
        }

        var entries = UlCfgService.ReadAll(ulCfgPath);
        var survivors = new List<GameEntry>();

        var duplicates = entries
            .GroupBy(e => e.GameId.ToUpperInvariant() + "\n" + e.DisplayName)
            .Where(g => g.Count() > 1)
            .ToList();
        if (duplicates.Count > 0)
        {
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Warning,
                Title = "Games listed twice in ul.cfg",
                Detail = string.Join(", ", duplicates.Select(g => $"\"{g.First().DisplayName}\" ({g.First().GameId})")),
                RepairText = "Remove the repeated entries (a backup is kept as ul.cfg.bak)",
                Repair = () =>
                {
                    UlCfgService.Backup(ulCfgPath);
                    UlCfgService.RemoveDuplicates(ulCfgPath);
                    // The entry that stays is the first one; give it the values
                    // of the copy that matched the files on the drive.
                    foreach (var keep in survivors)
                    {
                        UlCfgService.SetChunkCount(ulCfgPath, keep.GameId, keep.DisplayName, keep.ChunkCount);
                        UlCfgService.SetMedia(ulCfgPath, keep.GameId, keep.DisplayName, keep.Media);
                    }
                }
            });
        }

        // --- chunk files on the drive -----------------------------------
        var groups = new Dictionary<string, ChunkGroup>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(usbPath))
        {
            foreach (string path in Directory.EnumerateFiles(usbPath, "ul.*"))
            {
                ct.ThrowIfCancellationRequested();
                var m = ChunkNameRegex.Match(Path.GetFileName(path));
                if (!m.Success) continue;

                string key = m.Groups[1].Value + "|" + m.Groups[2].Value;
                if (!groups.TryGetValue(key, out var group))
                {
                    group = new ChunkGroup { Crc = m.Groups[1].Value.ToUpperInvariant(), GameId = m.Groups[2].Value };
                    groups[key] = group;
                }
                group.Parts[Convert.ToInt32(m.Groups[3].Value, 16)] = new FileInfo(path);
            }
        }

        var unmatched = new List<GameEntry>();

        foreach (var copies in entries.GroupBy(e => e.GameId.ToUpperInvariant() + "\n" + e.DisplayName))
        {
            ct.ThrowIfCancellationRequested();
            var entry = copies.First();

            string key = OplCrc32.ComputeHex(entry.DisplayName) + "|" + entry.GameId;
            if (!groups.TryGetValue(key, out var group))
            {
                unmatched.Add(entry);
                continue;
            }

            // Listed more than once with different part counts: go by the
            // copy that agrees with the files, never by position in the file.
            if (copies.Select(e => e.ChunkCount).Distinct().Count() > 1)
            {
                entry = copies.FirstOrDefault(e => group.IsContiguous && e.ChunkCount == group.Parts.Count) ?? entry;
                survivors.Add(entry);
            }

            group.Claimed = true;
            CheckEntryAgainstParts(issues, usbPath, ulCfgPath, entry, group);
        }

        // Entries without files: either the files are named for a different
        // title (renamed in ul.cfg by another tool), or they are gone.
        foreach (var entry in unmatched)
        {
            var candidates = groups.Values
                .Where(g => !g.Claimed && g.GameId.Equals(entry.GameId, StringComparison.OrdinalIgnoreCase)
                            && g.IsContiguous && g.Parts.Count == entry.ChunkCount)
                .ToList();

            bool Fits(GameEntry e, ChunkGroup g) =>
                g.GameId.Equals(e.GameId, StringComparison.OrdinalIgnoreCase) && g.IsContiguous && g.Parts.Count == e.ChunkCount;

            if (candidates.Count > 1 || (candidates.Count == 1 && unmatched.Count(e => Fits(e, candidates[0])) > 1))
            {
                // More than one way to pair entries and files: decide nothing,
                // and keep these files off the "unlisted" list.
                foreach (var g in candidates) g.Ambiguous = true;
                issues.Add(new LibraryIssue
                {
                    Severity = IssueSeverity.Error,
                    Title = $"\"{entry.DisplayName}\" will not start: its files cannot be identified",
                    Detail = $"Several games with the ID {entry.GameId} have files or entries that no longer match by name, and it is not possible to tell which belongs to which. Nothing can be repaired automatically here."
                });
            }
            else if (candidates.Count == 1)
            {
                var group = candidates[0];
                group.Claimed = true;
                issues.Add(new LibraryIssue
                {
                    Severity = IssueSeverity.Error,
                    Title = $"\"{entry.DisplayName}\" will not start: file names do not match its title",
                    Detail = $"The {group.Parts.Count} part(s) for {entry.GameId} are named for a different title (ul.{group.Crc}), so OPL cannot find them.",
                    RepairText = "Rename the parts to match the title in ul.cfg",
                    Repair = () => RenameGroup(usbPath, group, entry)
                });
            }
            else
            {
                issues.Add(new LibraryIssue
                {
                    Severity = IssueSeverity.Error,
                    Title = $"\"{entry.DisplayName}\" has no files",
                    Detail = $"ul.cfg lists {entry.ChunkCount} part(s) for {entry.GameId}, but none are on the drive.",
                    RepairText = "Remove the entry from ul.cfg (a backup is kept as ul.cfg.bak)",
                    Repair = () => { UlCfgService.Backup(ulCfgPath); UlCfgService.DeleteEntry(ulCfgPath, entry.GameId, entry.DisplayName); }
                });
            }
        }

        // Files without an entry
        foreach (var group in groups.Values.Where(g => !g.Claimed && !g.Ambiguous))
        {
            var files = group.Parts.Values.ToList();
            var stamps = Stamp(files);
            string crc = group.Crc;
            string groupId = group.GameId;

            // Parts that were copied to the drive by hand: complete, and the
            // disc inside really is this game. They only need an entry.
            if (group.HasValidSizes && group.Parts.Count <= byte.MaxValue && StartsWithGame(files[0].FullName, groupId))
            {
                var entry = new GameEntry
                {
                    GameId = groupId.ToUpperInvariant(),
                    DisplayName = NewNameFor(groupId, entries),
                    ChunkCount = (byte)group.Parts.Count,
                    Media = group.Parts.Count > 1 ? MediaType.DVD : Iso9660Reader.DetectMediaType(files[0].FullName)
                };
                var owner = group;
                issues.Add(new LibraryIssue
                {
                    Severity = IssueSeverity.Warning,
                    Title = $"A game is on the drive but not in ul.cfg: {groupId}",
                    Detail = $"{files.Count} part(s), {FormatSize(group.TotalBytes)}, hold a complete copy of {groupId}, but OPL only shows games that are listed in ul.cfg. This happens when the parts are copied to the drive by hand.",
                    RepairText = $"Add it to ul.cfg as \"{entry.DisplayName}\" (a backup is kept as ul.cfg.bak)",
                    Repair = () =>
                    {
                        EnsureUnchanged(stamps);
                        if (files.Any(f => !File.Exists(f.FullName)))
                            throw new IOException("The files are no longer there. Scan again.");
                        RenameGroup(usbPath, owner, entry);
                        UlCfgService.Backup(ulCfgPath);
                        UlCfgService.AppendEntry(ulCfgPath, entry);
                    }
                });
            }

            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Warning,
                Title = $"Unlisted game files for {group.GameId}",
                Detail = $"{files.Count} part(s), {FormatSize(group.TotalBytes)}, are not in ul.cfg, so OPL ignores them. They are usually left over from a failed copy or a deleted game.",
                RepairText = $"Delete these {files.Count} file(s) to free {FormatSize(group.TotalBytes)}",
                RepairDeletesData = true,
                Repair = () =>
                {
                    EnsureUnchanged(stamps);
                    if (UlCfgService.ReadAll(ulCfgPath).Any(e => e.GameId.Equals(groupId, StringComparison.OrdinalIgnoreCase)
                                                                 && OplCrc32.ComputeHex(e.DisplayName).Equals(crc, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("These files are listed in ul.cfg now. Scan again.");
                    foreach (var f in files) File.Delete(f.FullName);
                }
            });
        }

        // --- ISOs ------------------------------------------------------
        foreach (var mediaType in new[] { MediaType.DVD, MediaType.CD })
        {
            string folder = Path.Combine(usbPath, IsoSplitterService.FolderFor(mediaType));
            if (!Directory.Exists(folder)) continue;

            foreach (string path in Directory.EnumerateFiles(folder, "*.iso"))
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(path);
                string shown = $"{IsoSplitterService.FolderFor(mediaType)}/{fi.Name}";

                if (fi.Length == 0)
                {
                    issues.Add(new LibraryIssue
                    {
                        Severity = IssueSeverity.Error,
                        Title = $"Empty ISO: {shown}",
                        Detail = "The file is 0 bytes, usually from an interrupted copy.",
                        RepairText = "Delete the empty file",
                        RepairDeletesData = true,
                        Repair = () =>
                        {
                            if (new FileInfo(path).Length != 0)
                                throw new IOException("The file is no longer empty. Scan again.");
                            File.Delete(path);
                        }
                    });
                    continue;
                }

                var game = LibraryScanner.ReadIso(path, mediaType);
                if (game.GameId.Length == 0)
                {
                    issues.Add(new LibraryIssue
                    {
                        Severity = IssueSeverity.Warning,
                        Title = $"No Game ID readable: {shown}",
                        Detail = "The boot file could not be read from this image. OPL may not list it, and it cannot have cover art."
                    });
                }
            }
        }

        // --- artwork ---------------------------------------------------
        var legacyArt = ArtService.FindLegacyArt(usbPath);
        if (legacyArt.Count > 0)
        {
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Warning,
                Title = $"{legacyArt.Count} artwork file(s) are not PNG",
                Detail = "Current OPL versions only show PNG artwork, so these JPG/BMP files are not displayed on the console.",
                RepairText = "Create PNG copies next to them (the originals are kept)",
                Repair = () => { foreach (string path in legacyArt) ArtService.ConvertToPng(path); }
            });
        }

        return issues;
    }

    private static void CheckEntryAgainstParts(List<LibraryIssue> issues, string usbPath, string ulCfgPath, GameEntry entry, ChunkGroup group)
    {
        string name = $"\"{entry.DisplayName}\"";

        var missing = Enumerable.Range(0, entry.ChunkCount).Where(i => !group.Parts.ContainsKey(i)).ToList();
        if (missing.Count > 0)
        {
            var files = group.Parts.Values.ToList();
            var stamps = Stamp(files);
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Error,
                Title = $"{name} is incomplete",
                Detail = $"Part(s) {string.Join(", ", missing.Select(i => i.ToString("X2")))} of {entry.ChunkCount} are missing. The game will not run; add it again from the original ISO.",
                RepairText = $"Remove the game and its remaining {files.Count} file(s)",
                RepairDeletesData = true,
                Repair = () =>
                {
                    EnsureUnchanged(stamps);
                    if (missing.Any(i => File.Exists(Path.Combine(usbPath, IsoSplitterService.ChunkFileName(entry.DisplayName, entry.GameId, i)))))
                        throw new IOException("The missing parts are on the drive now. Scan again.");
                    UlCfgService.Backup(ulCfgPath);
                    UlCfgService.DeleteEntry(ulCfgPath, entry.GameId, entry.DisplayName);
                    foreach (var f in files) File.Delete(f.FullName);
                }
            });
            return;
        }

        if (group.Parts.Count > entry.ChunkCount && !(group.HasValidSizes && group.Parts.Count <= byte.MaxValue))
        {
            // Extra files that cannot be the rest of this game (the listed
            // last part is short, or the numbering has gaps): report only.
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Warning,
                Title = $"{name} has extra part files",
                Detail = $"ul.cfg lists {entry.ChunkCount} part(s) but {group.Parts.Count} files with this game's name are on the drive, and the extra ones do not continue the game. They may be left over from an earlier copy; check them before deleting anything."
            });
        }
        else if (group.Parts.Count > entry.ChunkCount)
        {
            byte actual = (byte)group.Parts.Count;
            issues.Add(new LibraryIssue
            {
                Severity = IssueSeverity.Error,
                Title = $"{name} has more parts than ul.cfg says",
                Detail = $"ul.cfg lists {entry.ChunkCount} part(s) but {actual} are on the drive, so OPL only reads the start of the game.",
                RepairText = $"Set the part count to {actual} (a backup is kept as ul.cfg.bak)",
                Repair = () => { UlCfgService.Backup(ulCfgPath); UlCfgService.SetChunkCount(ulCfgPath, entry.GameId, entry.DisplayName, actual); }
            });
        }

        // Every part except the last must be exactly 1 GiB.
        for (int i = 0; i < entry.ChunkCount; i++)
        {
            long length = group.Parts[i].Length;
            bool last = i == entry.ChunkCount - 1;
            if ((!last && length != IsoSplitterService.ChunkSize) || length == 0 || length > IsoSplitterService.ChunkSize)
            {
                issues.Add(new LibraryIssue
                {
                    Severity = IssueSeverity.Error,
                    Title = $"{name} has a part of the wrong size",
                    Detail = $"Part {i:X2} is {FormatSize(length)}; {(last ? "the last part must be between 1 byte and 1 GiB" : "it must be exactly 1 GiB")}. The copy was probably interrupted; add the game again from the original ISO."
                });
                break;
            }
        }
    }

    /// <summary>True when the first part is the start of a disc that boots the given ID.</summary>
    private static bool StartsWithGame(string firstPart, string gameId)
    {
        try
        {
            return string.Equals(Iso9660Reader.ExtractGameId(firstPart), gameId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A UL name for a game that has none: its title if known, else its ID, never one already taken.</summary>
    private static string NewNameFor(string gameId, List<GameEntry> entries)
    {
        string baseName = GameTitleDatabase.Lookup(gameId) is { Length: > 0 } title
            ? GameTitleDatabase.Fit(title, Iso9660Reader.MaxUlNameLength)
            : gameId.ToUpperInvariant();
        if (baseName.Length == 0) baseName = gameId.ToUpperInvariant();

        string name = baseName;
        for (int n = 2; entries.Any(e => e.GameId.Equals(gameId, StringComparison.OrdinalIgnoreCase) && e.DisplayName == name); n++)
        {
            string suffix = $" ({n})";
            name = baseName[..Math.Min(baseName.Length, Iso9660Reader.MaxUlNameLength - suffix.Length)].TrimEnd() + suffix;
        }
        return name;
    }

    private static List<(string Path, long Length, DateTime Written)> Stamp(IEnumerable<FileInfo> files) =>
        files.Select(f => (f.FullName, f.Length, f.LastWriteTimeUtc)).ToList();

    /// <summary>Refuses to go on when a file is not the one the scan looked at.</summary>
    private static void EnsureUnchanged(List<(string Path, long Length, DateTime Written)> stamps)
    {
        foreach (var (path, length, written) in stamps)
        {
            var now = new FileInfo(path);
            if (now.Exists && (now.Length != length || now.LastWriteTimeUtc != written))
                throw new IOException($"\"{now.Name}\" has changed since the scan. Scan again.");
        }
    }

    private static void RenameGroup(string usbPath, ChunkGroup group, GameEntry entry)
    {
        foreach (var (part, file) in group.Parts)
        {
            string target = Path.Combine(usbPath, IsoSplitterService.ChunkFileName(entry.DisplayName, entry.GameId, part));
            if (File.Exists(target) && !string.Equals(target, file.FullName, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"\"{Path.GetFileName(target)}\" already exists.");
        }
        foreach (var (part, file) in group.Parts)
            if (!string.Equals(file.Name, IsoSplitterService.ChunkFileName(entry.DisplayName, entry.GameId, part), StringComparison.OrdinalIgnoreCase))
                File.Move(file.FullName, Path.Combine(usbPath, IsoSplitterService.ChunkFileName(entry.DisplayName, entry.GameId, part)));
    }

    public static string FormatSize(long bytes)
    {
        double gib = bytes / (1024.0 * 1024 * 1024);
        if (gib >= 1) return $"{gib:F2} GiB";
        double mib = bytes / (1024.0 * 1024);
        return mib >= 1 ? $"{mib:F0} MiB" : $"{bytes / 1024.0:F0} KiB";
    }
}
