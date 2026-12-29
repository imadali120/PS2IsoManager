using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using PS2IsoManager.Views;

namespace PS2IsoManager.ViewModels;

public class MainViewModel : ViewModelBase
{
    private const long SpaceMargin = 4 * 1024 * 1024; // room for ul.cfg and file system overhead

    private readonly AppSettings _settings;
    private readonly Func<bool> _otherLibraryBusy;

    private string _usbPath = string.Empty;
    private GameEntryViewModel? _selectedGame;
    private string _statusText = "Ready";
    private bool _isBusy;
    private bool _isLoading;
    private string _searchText = string.Empty;
    private string _freeSpaceText = string.Empty;
    private string _fileSystemText = string.Empty;
    private long _totalBytes;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _backgroundCts;

    public MainViewModel() : this(AppSettings.Load(), restoreFolder: true, () => false) { }

    internal MainViewModel CreateSecondaryLibrary() =>
        new(_settings, restoreFolder: false, () => IsBusy || IsLoading);

    private MainViewModel(AppSettings settings, bool restoreFolder, Func<bool> otherLibraryBusy)
    {
        _settings = settings;
        _otherLibraryBusy = otherLibraryBusy;
        Games = new ObservableCollection<GameEntryViewModel>();
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = MatchesSearch;
        ApplySort();

        SelectFolderCommand = new RelayCommand(SelectFolder, () => !IsBusy);
        AddGameCommand = new RelayCommand(AddGame, () => !IsBusy && HasUsbPath);
        RefreshCommand = new RelayCommand(() => _ = LoadGamesAsync(), () => !IsBusy && HasUsbPath);
        DeleteGameCommand = new RelayCommand(DeleteGame, () => CanChangeGame);
        RenameGameCommand = new RelayCommand(() => RenameGame(null), () => CanChangeGame);
        LookupNameCommand = new RelayCommand(LookupName, () => CanChangeGame);
        ConvertGameCommand = new RelayCommand(ConvertGame, () => CanChangeGame);
        ChangeMediaCommand = new RelayCommand(ChangeMedia, () => CanChangeGame);
        OpenLocationCommand = new RelayCommand(OpenLocation, () => SelectedGame != null);
        DownloadArtCommand = new RelayCommand(DownloadArt, () => CanChangeGame);
        UploadCoverCommand = new RelayCommand(UploadCover, () => CanChangeGame && HasUsbPath);
        DownloadCoversCommand = new RelayCommand(() => DownloadMissingArt(new[] { ArtType.Cover }), () => !IsBusy && Games.Count > 0);
        DownloadAllArtCommand = new RelayCommand(() => DownloadMissingArt(ArtService.AllTypes), () => !IsBusy && Games.Count > 0);
        VerifyLibraryCommand = new RelayCommand(VerifyLibrary, () => !IsBusy && HasUsbPath);
        CheckAllDataCommand = new RelayCommand(() => CheckGameData(Games.ToList(), askFirst: true), () => SaveChecksums && !IsBusy && !IsLoading && Games.Count > 0);
        CheckGameDataCommand = new RelayCommand(() => { if (SelectedGame != null) CheckGameData(new[] { SelectedGame }, askFirst: false); }, () => SaveChecksums && CanChangeGame);
        UpdateTitlesCommand = new RelayCommand(UpdateTitles, () => !IsBusy);
        CancelBackgroundCommand = new RelayCommand(() => _backgroundCts?.Cancel(), () => CanCancelBackground);
        SetSortCommand = new RelayCommand(p => SortMode = p as string ?? "Name");
        SetFormatCommand = new RelayCommand(p => FormatMode = p as string ?? "Auto");
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);

        // Try to restore last path
        if (restoreFolder && !string.IsNullOrEmpty(_settings.LastPath) && Directory.Exists(_settings.LastPath))
        {
            UsbPath = _settings.LastPath;
            _ = LoadGamesAsync();
        }
    }

    // ------------------------------------------------------------------
    // State
    // ------------------------------------------------------------------

    public ObservableCollection<GameEntryViewModel> Games { get; }

    /// <summary>The games after search and sort; this is what the list shows.</summary>
    public ICollectionView GamesView { get; }

    public string UsbPath
    {
        get => _usbPath;
        set
        {
            if (SetProperty(ref _usbPath, value))
            {
                OnPropertyChanged(nameof(HasUsbPath));
                OnPropertyChanged(nameof(FolderActionLabel));
                OnPropertyChanged(nameof(LibrarySummary));
            }
        }
    }

    public bool HasUsbPath => !string.IsNullOrEmpty(UsbPath);
    public string FolderActionLabel => HasUsbPath ? "Close Folder" : "Select Folder…";

    public GameEntryViewModel? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (SetProperty(ref _selectedGame, value))
            {
                OnPropertyChanged(nameof(HasSelectedGame));
                OnPropertyChanged(nameof(ConvertText));
                if (value != null && HasUsbPath)
                {
                    try { value.RefreshArt(UsbPath); } catch { }
                }
            }
        }
    }

    public bool HasSelectedGame => SelectedGame != null;

    public string ConvertText => SelectedGame?.IsDirectIso == true ? "Convert to UL" : "Convert to ISO";

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True while the library is being read from the drive.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>The folder the games currently in the list were read from.</summary>
    private string? _loadedPath;

    /// <summary>Changing the drive is allowed only when the list shows what is on it.</summary>
    private bool CanChangeGame => !IsBusy && !IsLoading && !_otherLibraryBusy() && SelectedGame != null;

    internal void SetLibraryRows(string path, IEnumerable<GameEntryViewModel> games)
    {
        _loadCts?.Cancel();
        SelectedGame = null;
        Games.Clear();
        UsbPath = path;
        _loadedPath = path;
        foreach (var game in games) Games.Add(game);
        UpdateStats();
    }

    public bool CanCancelBackground => _backgroundCts != null;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(HasSearchText));
                GamesView.Refresh();
                UpdateStats();
            }
        }
    }

    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);

    public string SortMode
    {
        get => _settings.SortMode;
        set
        {
            if (_settings.SortMode == value) return;
            _settings.SortMode = value;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SortLabel));
            ApplySort();
        }
    }

    public string SortLabel => $"Sort: {SortMode}";

    /// <summary>"Auto" (ISO when it fits on the drive, otherwise UL), "Iso" or "Ul".</summary>
    public string FormatMode
    {
        get => _settings.FormatMode;
        set
        {
            if (_settings.FormatMode == value) return;
            _settings.FormatMode = value;
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(FormatLabel));
        }
    }

    public string FormatLabel => "Format: " + FormatMode switch { "Ul" => "UL", "Iso" => "ISO", _ => "Auto" };

    public bool VerifyAfterTransfer
    {
        get => _settings.VerifyAfterTransfer;
        set
        {
            if (_settings.VerifyAfterTransfer == value) return;
            _settings.VerifyAfterTransfer = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Off: no checksums are saved or compared, and Check Game Data is
    /// unavailable. Checksums already on the drive are left alone.
    /// </summary>
    public bool SaveChecksums
    {
        get => _settings.SaveChecksums;
        set
        {
            if (_settings.SaveChecksums == value) return;
            _settings.SaveChecksums = value;
            _settings.Save();
            OnPropertyChanged();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool LookupGameNames
    {
        get => _settings.LookupGameNames;
        set
        {
            if (_settings.LookupGameNames == value) return;
            _settings.LookupGameNames = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    // Status bar
    public int CdCount => Games.Count(g => g.Media == MediaType.CD);
    public int DvdCount => Games.Count(g => g.Media == MediaType.DVD);
    public string TotalSizeText => LibraryVerifier.FormatSize(_totalBytes);
    public string LibrarySummary => $"{UsbPath} · {CountText} · {TotalSizeText}";
    public string FreeSpaceText { get => _freeSpaceText; private set => SetProperty(ref _freeSpaceText, value); }
    private string _storageSummary = string.Empty;
    public string StorageSummary { get => _storageSummary; private set => SetProperty(ref _storageSummary, value); }
    public string FileSystemText { get => _fileSystemText; private set => SetProperty(ref _fileSystemText, value); }
    public bool HasDriveInfo => !string.IsNullOrEmpty(FreeSpaceText);

    public string CountText
    {
        get
        {
            int shown = GamesView.Cast<object>().Count();
            return shown == Games.Count ? $"{Games.Count} game(s)" : $"{shown} of {Games.Count} game(s)";
        }
    }

    private void UpdateStats()
    {
        _totalBytes = Games.Sum(g => g.SizeBytes);
        OnPropertyChanged(nameof(CdCount));
        OnPropertyChanged(nameof(DvdCount));
        OnPropertyChanged(nameof(TotalSizeText));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(LibrarySummary));
    }

    private async void UpdateDriveInfo()
    {
        string usb = UsbPath;
        if (string.IsNullOrEmpty(usb))
        {
            FreeSpaceText = FileSystemText = string.Empty;
            StorageSummary = string.Empty;
        }
        else
        {
            var (free, fs, storage) = await Task.Run(() => (IsoSplitterService.GetFreeSpace(usb),
                IsoSplitterService.GetFileSystem(usb), TransferView.FormatStorage(usb)));
            if (usb != UsbPath) return;
            FreeSpaceText = free != null ? $"{LibraryVerifier.FormatSize(free.Value)} free" : string.Empty;
            FileSystemText = fs ?? string.Empty;
            StorageSummary = storage;
        }
        OnPropertyChanged(nameof(HasDriveInfo));
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------

    public ICommand SelectFolderCommand { get; }
    public ICommand AddGameCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand DeleteGameCommand { get; }
    public ICommand RenameGameCommand { get; }
    public ICommand LookupNameCommand { get; }
    public ICommand ConvertGameCommand { get; }
    public ICommand ChangeMediaCommand { get; }
    public ICommand OpenLocationCommand { get; }
    public ICommand DownloadArtCommand { get; }
    public ICommand UploadCoverCommand { get; }
    public ICommand DownloadCoversCommand { get; }
    public ICommand DownloadAllArtCommand { get; }
    public ICommand VerifyLibraryCommand { get; }
    public ICommand CheckAllDataCommand { get; }
    public ICommand CheckGameDataCommand { get; }
    public ICommand UpdateTitlesCommand { get; }
    public ICommand CancelBackgroundCommand { get; }
    public ICommand SetSortCommand { get; }
    public ICommand SetFormatCommand { get; }
    public ICommand ClearSearchCommand { get; }

    // ------------------------------------------------------------------
    // Search and sort
    // ------------------------------------------------------------------

    private bool MatchesSearch(object item)
    {
        if (string.IsNullOrWhiteSpace(_searchText)) return true;
        var game = (GameEntryViewModel)item;
        string term = _searchText.Trim();
        return game.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
            || game.GameId.Contains(term, StringComparison.OrdinalIgnoreCase)
            || game.GameId.Replace("_", "").Replace(".", "").Replace("-", "")
                   .Contains(term.Replace("_", "").Replace(".", "").Replace("-", ""), StringComparison.OrdinalIgnoreCase)
                   && term.Any(char.IsDigit);
    }

    private void ApplySort()
    {
        if (GamesView is ListCollectionView view)
            view.CustomSort = new GameComparer(SortMode);
    }

    internal sealed class GameComparer(string mode) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            var a = (GameEntryViewModel)x!;
            var b = (GameEntryViewModel)y!;
            int result = mode switch
            {
                "ID" => string.Compare(a.GameId, b.GameId, StringComparison.OrdinalIgnoreCase),
                "Size" => b.SizeBytes.CompareTo(a.SizeBytes), // largest first
                "Format" => string.Compare(a.FormatShort, b.FormatShort, StringComparison.Ordinal),
                "Media" => a.Media.CompareTo(b.Media),
                _ => 0
            };
            return result != 0 ? result : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ------------------------------------------------------------------
    // Loading
    // ------------------------------------------------------------------

    private void SelectFolder()
    {
        if (HasUsbPath)
        {
            CloseLibraryFolder();
            return;
        }

        var dlg = new OpenFolderDialog
        {
            Title = "Select USB Drive / OPL Folder"
        };
        if (dlg.ShowDialog() == true)
        {
            _ = OpenLibraryFolderAsync(dlg.FolderName);
        }
    }

    internal Task OpenLibraryFolderAsync(string path)
    {
        UsbPath = path;
        _settings.LastPath = path;
        _settings.Save();
        return LoadGamesAsync();
    }

    internal void CloseLibraryFolder()
    {
        _loadCts?.Cancel();
        _loadedPath = null;
        IsLoading = false;
        SelectedGame = null;
        Games.Clear();
        UsbPath = string.Empty;
        _settings.LastPath = string.Empty;
        _settings.Save();
        UpdateStats();
        UpdateDriveInfo();
        StatusText = "Folder closed.";
    }

    /// <summary>
    /// Reads the library on a background thread, then decodes covers in the
    /// background too, so a large or slow drive never freezes the window.
    /// </summary>
    internal async Task LoadGamesAsync(Func<GameEntryViewModel, bool>? select = null)
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        string usb = UsbPath;

        if (select == null && SelectedGame != null)
        {
            string key = KeyOf(SelectedGame);
            select = g => KeyOf(g) == key;
        }

        // Games from another folder must never stay selectable: every action
        // works on the current folder.
        if (!string.Equals(_loadedPath, usb, StringComparison.OrdinalIgnoreCase))
        {
            SelectedGame = null;
            Games.Clear();
            UpdateStats();
        }
        _loadedPath = usb;

        IsLoading = true;
        StatusText = "Scanning...";
        UpdateDriveInfo();

        try
        {
            var entries = await Task.Run(() => LibraryScanner.Scan(usb, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;

            Games.Clear();
            foreach (var entry in entries)
                Games.Add(new GameEntryViewModel(entry));

            SelectedGame = select != null ? Games.FirstOrDefault(select) : null;
            UpdateStats();
            StatusText = $"Loaded {Games.Count} game(s) from {usb}";

            var snapshot = Games.ToList();
            _ = Task.Run(() =>
            {
                foreach (var game in snapshot)
                {
                    if (cts.IsCancellationRequested) return;
                    try { game.LoadCover(usb); } catch { }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // Drive unplugged, ul.cfg locked, access denied...
            Games.Clear();
            SelectedGame = null;
            UpdateStats();
            StatusText = $"Could not read {usb}: {ex.Message}";
        }
        finally
        {
            if (_loadCts == cts)
                IsLoading = false;
        }
    }

    private static string KeyOf(GameEntryViewModel game) =>
        $"{game.IsDirectIso}|{game.GameId}|{game.DisplayName}|{game.IsoFileName}";

    // ------------------------------------------------------------------
    // Adding games
    // ------------------------------------------------------------------

    private void AddGame()
        => _ = PickAndAddGamesAsync();

    internal async Task PickAndAddGamesAsync(string? destination = null, IReadOnlyList<GameEntryViewModel>? existing = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select PS2 ISO(s)",
            Filter = "PS2 ISO Files (*.iso)|*.iso|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() == true)
            await AddGamesAsync(dlg.FileNames, destination, existing);
    }

    /// <summary>
    /// Reads the given ISOs, shows them in one editable queue, then imports
    /// them all in a single run.
    /// </summary>
    public async Task AddGamesAsync(IEnumerable<string> paths, string? destination = null,
        IReadOnlyList<GameEntryViewModel>? existing = null)
    {
        if (IsBusy || IsLoading || (destination == null && !HasUsbPath)) return;

        var files = paths.Where(p => p.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                         .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) return;

        string usb = destination ?? UsbPath;
        if (!Directory.Exists(usb))
        {
            ShowError($"The target folder is not available:\n{usb}");
            return;
        }

        ImportContext context;
        List<ImportItem> items;

        IsBusy = true;
        try
        {
            if (LookupGameNames && !GameTitleDatabase.IsLoaded)
            {
                StatusText = "Getting the list of game names...";
                await GameTitleDatabase.EnsureLoadedAsync();
            }

            StatusText = $"Reading {files.Count} ISO(s)...";
            string formatMode = FormatMode;
            bool lookup = LookupGameNames;

            (context, items) = await Task.Run(() =>
            {
                var ctx = new ImportContext
                {
                    UsbPath = usb,
                    FreeSpace = IsoSplitterService.GetFreeSpace(usb),
                    FileSystem = IsoSplitterService.GetFileSystem(usb),
                    MaxFileSize = IsoSplitterService.GetMaxFileSize(usb)
                };
                var list = new List<ImportItem>();
                foreach (string file in files)
                {
                    var item = Analyze(file, ctx.MaxFileSize, formatMode, lookup);
                    if (item != null) list.Add(item);
                }
                return (ctx, list);
            });
        }
        catch (Exception ex)
        {
            ShowError($"Could not read the selected files: {ex.Message}");
            StatusText = "Nothing added.";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (items.Count == 0)
        {
            ShowError("None of the selected files could be read.");
            StatusText = "Nothing added.";
            return;
        }

        context.Existing = existing?.ToList() ?? Games.ToList();
        context.Verify = VerifyAfterTransfer;

        var queue = new ImportQueueDialog(items, context) { Owner = Application.Current.MainWindow };
        if (queue.ShowDialog() != true)
        {
            StatusText = "Nothing added.";
            return;
        }

        VerifyAfterTransfer = queue.Verify;
        RunImport(queue.Items.ToList(), usb, queue.Verify, updateMainLibrary: destination == null);
    }

    private static ImportItem? Analyze(string file, long maxFileSize, string formatMode, bool lookup)
    {
        var fi = new FileInfo(file);
        if (!fi.Exists || fi.Length == 0) return null;

        string? id = Iso9660Reader.ExtractGameId(file);
        bool useUl = formatMode == "Ul" || fi.Length > maxFileSize;
        int limit = useUl ? Iso9660Reader.MaxUlNameLength : Iso9660Reader.MaxIsoNameLength;

        string? title = lookup ? GameTitleDatabase.Lookup(id) : null;
        string name = title != null
            ? GameTitleDatabase.Fit(title, limit)
            : Path.GetFileNameWithoutExtension(file);
        if (name.Length > limit) name = name.Substring(0, limit).TrimEnd();

        return new ImportItem
        {
            SourcePath = file,
            FileName = fi.Name,
            SizeBytes = fi.Length,
            IdDetected = id != null,
            GameId = id ?? string.Empty,
            Name = name,
            UseUl = useUl,
            Media = Iso9660Reader.DetectMediaType(file)
        };
    }

    private void RunImport(List<ImportItem> items, string usb, bool verify, bool updateMainLibrary)
    {
        var added = new List<GameEntryViewModel>();
        bool checksums = SaveChecksums;

        IsBusy = true;
        BatchOutcome outcome;
        try
        {
            StatusText = $"Adding {items.Count} game(s)...";
            var chunkCounts = new Dictionary<ImportItem, byte>();
            var isoNames = new Dictionary<ImportItem, string>();
            var hashes = new Dictionary<ImportItem, byte[]>();
            void Keep(ImportItem item, byte[] hash) { lock (hashes) hashes[item] = hash; }

            outcome = RunBatch(items,
                title: i => i.TrimmedName,
                bytes: i => i.SizeBytes,
                action: i => i.UseUl ? "Splitting" : "Copying",
                verify,
                work: async (item, progress, ct) =>
                {
                    if (item.UseUl)
                    {
                        byte count = await IsoSplitterService.SplitAsync(
                            item.SourcePath, usb, item.TrimmedName, item.TrimmedId, progress, ct, verify, h => Keep(item, h));
                        lock (chunkCounts) chunkCounts[item] = count;
                    }
                    else
                    {
                        string fileName = await IsoSplitterService.CopyIsoAsync(
                            item.SourcePath, usb, item.TrimmedName, item.TrimmedId, item.Media, progress, ct, verify, h => Keep(item, h));
                        lock (isoNames) isoNames[item] = fileName;
                    }
                },
                onDone: item =>
                {
                    GameEntry entry;
                    if (item.UseUl)
                    {
                        entry = new GameEntry
                        {
                            DisplayName = item.TrimmedName,
                            GameId = item.TrimmedId,
                            ChunkCount = chunkCounts[item],
                            Media = item.Media,
                            Source = GameSource.UlCfg,
                            SizeBytes = item.SizeBytes
                        };

                        try
                        {
                            UlCfgService.AppendEntry(Path.Combine(usb, "ul.cfg"), entry);
                        }
                        catch
                        {
                            // Chunks without a ul.cfg entry are invisible to OPL; remove them.
                            try { IsoSplitterService.DeleteChunks(usb, entry.DisplayName, entry.GameId, entry.ChunkCount); } catch { }
                            throw;
                        }
                    }
                    else
                    {
                        string fileName = isoNames[item];
                        entry = LibraryScanner.ReadIso(Path.Combine(usb, IsoSplitterService.FolderFor(item.Media), fileName), item.Media);
                    }

                    // Saved under the ID the library will show for it, so a
                    // later data check finds it.
                    if (checksums && hashes.TryGetValue(item, out var hash))
                        ChecksumStore.Record(usb, entry.GameId, item.SizeBytes, hash);

                    if (updateMainLibrary)
                    {
                        var vm = new GameEntryViewModel(entry);
                        Games.Add(vm);
                        added.Add(vm);
                    }
                });
        }
        finally
        {
            IsBusy = false;
        }

        if (added.Count > 0)
        {
            SelectedGame = added[^1];
            _ = Task.Run(() => { foreach (var vm in added) { try { vm.LoadCover(usb); } catch { } } });
        }
        UpdateStats();
        UpdateDriveInfo();
        ReportOutcome(outcome, "Added", "added");
    }

    // ------------------------------------------------------------------
    // Batch runner
    // ------------------------------------------------------------------

    private sealed record BatchOutcome(int Completed, int Total, List<(string Title, string Error)> Failures, bool Cancelled);

    /// <summary>
    /// Runs one transfer per item behind a single progress dialog. A failed
    /// item is recorded and the run goes on; Cancel stops the whole run.
    /// <paramref name="onDone"/> runs on the UI thread after each success.
    /// </summary>
    private static BatchOutcome RunBatch<T>(
        IReadOnlyList<T> items,
        Func<T, string> title,
        Func<T, long> bytes,
        Func<T, string> action,
        bool verify,
        Func<T, IProgress<TransferProgress>, CancellationToken, Task> work,
        Action<T> onDone)
    {
        var dlg = new ProgressDialog { Owner = Application.Current.MainWindow };
        dlg.SetBatch(items.Count, items.Sum(i => bytes(i) * (verify ? 2 : 1)));

        int completed = 0;
        bool cancelled = false;
        var failures = new List<(string, string)>();

        dlg.Loaded += async (_, _) =>
        {
            var ct = dlg.CancellationToken;
            var progress = dlg.AsProgress();

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                dlg.BeginItem(i, title(item), bytes(item), verify, action(item));
                try
                {
                    await Task.Run(() => work(item, progress, ct));
                    onDone(item);
                    completed++;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failures.Add((title(item), ex.Message));
                }
            }

            dlg.CloseDialog();
        };

        dlg.ShowDialog();
        return new BatchOutcome(completed, items.Count, failures, cancelled);
    }

    private void ReportOutcome(BatchOutcome outcome, string verbDone, string verbLower)
    {
        var parts = new List<string> { $"{verbDone} {outcome.Completed} of {outcome.Total} game(s)" };
        if (outcome.Failures.Count > 0) parts.Add($"{outcome.Failures.Count} failed");
        if (outcome.Cancelled) parts.Add("cancelled");
        StatusText = string.Join(" · ", parts);

        if (outcome.Failures.Count > 0)
        {
            string list = string.Join("\n\n", outcome.Failures.Select(f => $"{f.Title}:\n{f.Error}"));
            ShowError($"{outcome.Failures.Count} game(s) could not be {verbLower}. Nothing was left behind for them.\n\n{list}");
        }
    }

    // ------------------------------------------------------------------
    // Delete / rename
    // ------------------------------------------------------------------

    private void DeleteGame()
    {
        var game = SelectedGame;
        if (game == null) return;

        string deleteDetail = game.IsDirectIso
            ? "This will delete the ISO file."
            : "This will remove the ul.cfg entry and all chunk files.";
        string idText = game.GameId.Length > 0 ? $" ({game.GameId})" : "";

        var result = MessageDialog.Show(
            $"Delete \"{game.DisplayName}\"{idText}?\n\n{deleteDetail}",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (game.IsDirectIso)
            {
                IsoSplitterService.DeleteIso(UsbPath, game.IsoFileName!, game.Media);
            }
            else
            {
                // Remove from ul.cfg first: if that fails nothing has been
                // touched, and if deleting a chunk fails afterwards the
                // leftovers are merely unused files, not a broken game.
                string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                UlCfgService.DeleteEntry(ulCfgPath, game.GameId, game.DisplayName);
                IsoSplitterService.DeleteChunks(UsbPath, game.DisplayName, game.GameId, game.ChunkCount);
            }

            Games.Remove(game);
            if (!Games.Any(g => g.GameId.Equals(game.GameId, StringComparison.OrdinalIgnoreCase) && g.SizeBytes == game.SizeBytes))
                ChecksumStore.Forget(UsbPath, game.GameId, game.SizeBytes);
            SelectedGame = null;
            UpdateStats();
            UpdateDriveInfo();
            StatusText = $"Deleted: {game.DisplayName}";
        }
        catch (Exception ex)
        {
            ShowError($"Error deleting game: {ex.Message}");
            _ = LoadGamesAsync();
        }
    }

    private void RenameGame(string? suggestion)
    {
        var game = SelectedGame;
        if (game == null) return;

        int limit = game.IsDirectIso ? Iso9660Reader.MaxIsoNameLength : Iso9660Reader.MaxUlNameLength;
        string initial = suggestion ?? game.DisplayName;
        if (initial.Length > limit) initial = initial.Substring(0, limit);

        string? newName = InputDialog.Show("Rename Game",
            $"Name shown in OPL (max {limit} characters):", initial, limit);

        if (string.IsNullOrWhiteSpace(newName)) return;
        newName = newName.Trim();
        if (game.IsDirectIso)
            newName = IsoSplitterService.SanitizeFileNamePart(newName);
        if (newName == game.DisplayName && (!game.IsDirectIso ||
            IsoSplitterService.BuildIsoFileName(game.GameId, newName) == game.IsoFileName)) return;

        try
        {
            string oldName = game.DisplayName;

            if (game.IsDirectIso)
            {
                string newFileName = IsoSplitterService.BuildIsoFileName(game.GameId, newName);
                IsoSplitterService.RenameIso(UsbPath, game.IsoFileName!, newFileName, game.Media);
                game.IsoFileName = newFileName;
            }
            else
            {
                if (Games.Any(g => g != game && !g.IsDirectIso
                        && g.GameId.Equals(game.GameId, StringComparison.OrdinalIgnoreCase)
                        && OplCrc32.Compute(g.DisplayName) == OplCrc32.Compute(newName)))
                {
                    throw new IOException("Another game with this ID already uses that name.");
                }

                // Rename chunk files (CRC changes with name)
                IsoSplitterService.RenameChunks(UsbPath, oldName, newName, game.GameId, game.ChunkCount);

                // Update ul.cfg; if that fails, put the chunks back so the
                // game still matches its existing entry.
                try
                {
                    string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                    if (!UlCfgService.RenameEntry(ulCfgPath, game.GameId, oldName, newName))
                        throw new IOException("The game is no longer listed in ul.cfg. Press Refresh (F5).");
                }
                catch
                {
                    try { IsoSplitterService.RenameChunks(UsbPath, newName, oldName, game.GameId, game.ChunkCount); } catch { }
                    throw;
                }
            }

            game.DisplayName = newName;
            GamesView.Refresh();
            StatusText = $"Renamed: \"{oldName}\" → \"{newName}\"";
        }
        catch (Exception ex)
        {
            ShowError($"Error renaming game: {ex.Message}");
        }
    }

    private async void LookupName()
    {
        var game = SelectedGame;
        if (game == null) return;

        if (!Iso9660Reader.IsStandardSerial(game.GameId))
        {
            StatusText = "Names can only be looked up for standard IDs such as SLUS_202.65.";
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "Looking up the game name...";
            await GameTitleDatabase.EnsureLoadedAsync();
        }
        finally
        {
            IsBusy = false;
        }

        string? title = GameTitleDatabase.Lookup(game.GameId);
        if (title == null)
        {
            if (SelectedGame == game && game.IsDirectIso &&
                IsoSplitterService.BuildIsoFileName(game.GameId, game.DisplayName) != game.IsoFileName)
            {
                RenameGame(GameTitleDatabase.Fit(game.DisplayName, Iso9660Reader.MaxIsoNameLength));
                return;
            }
            StatusText = GameTitleDatabase.IsLoaded
                ? $"No name found for {game.GameId}."
                : "The list of game names could not be downloaded.";
            return;
        }

        StatusText = $"{game.GameId}: {title}";
        int limit = game.IsDirectIso ? Iso9660Reader.MaxIsoNameLength : Iso9660Reader.MaxUlNameLength;
        if (SelectedGame == game)
            RenameGame(GameTitleDatabase.Fit(title, limit));
    }

    private async void UpdateTitles()
    {
        IsBusy = true;
        try
        {
            StatusText = "Downloading the list of game names...";
            bool ok = await GameTitleDatabase.EnsureLoadedAsync(forceDownload: true);
            StatusText = ok
                ? $"Game names ready: {GameTitleDatabase.Count:N0} titles."
                : "The list of game names could not be downloaded.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------
    // Convert / media / location
    // ------------------------------------------------------------------

    private void ConvertGame()
    {
        var game = SelectedGame;
        if (game == null) return;

        try
        {
            if (game.IsDirectIso)
                ConvertIsoToUl(game);
            else
                ConvertUlToIso(game);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            ShowError($"Error converting game: {ex.Message}");
            _ = LoadGamesAsync();
        }
    }

    private void ConvertUlToIso(GameEntryViewModel game)
    {
        string usb = UsbPath;
        string name = game.DisplayName;
        string id = game.GameId;
        bool verify = VerifyAfterTransfer;

        var parts = IsoSplitterService.ChunkPaths(usb, name, id, game.ChunkCount);
        if (parts.Length == 0 || parts.Any(p => !File.Exists(p)))
        {
            ShowError("Some parts of this game are missing. Run Tools → Verify Library first.");
            return;
        }

        // Only join a set of parts that is exactly what ul.cfg describes;
        // anything else would produce a broken ISO and then remove the parts.
        var lengths = parts.Select(p => new FileInfo(p).Length).ToArray();
        bool extraPart = File.Exists(Path.Combine(usb, IsoSplitterService.ChunkFileName(name, id, parts.Length)));
        bool sizesOk = lengths[^1] > 0 && lengths[^1] <= IsoSplitterService.ChunkSize
                       && lengths.Take(lengths.Length - 1).All(l => l == IsoSplitterService.ChunkSize);
        if (extraPart || !sizesOk)
        {
            ShowError("The parts of this game on the drive do not match what ul.cfg says about it. Run Tools → Verify Library first.");
            return;
        }

        if (id.Length > Iso9660Reader.MaxIsoGameIdLength)
        {
            ShowError($"This game boots \"{id}\". OPL cuts 12-character boot file names short when a game is stored as an ISO, so it has to stay in UL format.");
            return;
        }

        long size = lengths.Sum();
        if (size > IsoSplitterService.GetMaxFileSize(usb))
        {
            ShowError($"This game is {LibraryVerifier.FormatSize(size)}. A single file that large does not fit on this drive's file system (FAT32 stops at 4 GiB), so it has to stay in UL format.");
            return;
        }
        if (!HasRoomFor(usb, size)) return;

        string folder = IsoSplitterService.FolderFor(game.Media);
        string isoName = IsoSplitterService.BuildIsoFileName(id, name);
        string target = Path.Combine(usb, folder, isoName);

        if (MessageDialog.Show(
                $"Convert \"{name}\" to a single ISO in the {folder} folder?\n\n" +
                $"This needs {LibraryVerifier.FormatSize(size)} of free space while it runs. " +
                "The UL parts are only removed after the ISO has been written" + (verify ? " and verified." : "."),
                "Convert to ISO", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        byte[]? sourceHash = null;
        bool checksums = SaveChecksums;
        IsBusy = true;
        BatchOutcome outcome;
        try
        {
            outcome = RunBatch(new[] { game },
                title: g => g.DisplayName, bytes: _ => size, action: _ => "Joining", verify,
                work: (_, progress, ct) => IsoSplitterService.JoinAsync(parts, target, progress, ct, verify,
                    h => { if (checksums) { StopIfDamaged(usb, id, size, h); sourceHash = h; } }),
                onDone: _ =>
                {
                    if (sourceHash != null) ChecksumStore.RecordIfAbsent(usb, id, size, sourceHash);
                    UlCfgService.DeleteEntry(Path.Combine(usb, "ul.cfg"), id, name);
                    IsoSplitterService.DeleteChunks(usb, name, id, (byte)parts.Length);
                });
        }
        finally
        {
            IsBusy = false;
        }

        ReportOutcome(outcome, "Converted", "converted");
        _ = LoadGamesAsync(g => g.IsDirectIso && string.Equals(g.IsoFileName, isoName, StringComparison.OrdinalIgnoreCase));
    }

    private void ConvertIsoToUl(GameEntryViewModel game)
    {
        string usb = UsbPath;
        bool verify = VerifyAfterTransfer;
        string source = Path.Combine(usb, IsoSplitterService.FolderFor(game.Media), game.IsoFileName!);
        if (!File.Exists(source))
        {
            ShowError("The ISO file is no longer there. Press Refresh (F5).");
            return;
        }

        string id = game.GameId;
        if (!Iso9660Reader.IsUsableGameId(id))
        {
            string? input = InputDialog.Show("Game ID Needed",
                "UL format needs the boot file name as ID (e.g. SLUS_202.65), and none could be read from this ISO:",
                "", Iso9660Reader.MaxGameIdLength);
            if (input == null) return;
            id = input.Trim().ToUpperInvariant();
            if (!Iso9660Reader.IsUsableGameId(id))
            {
                ShowError($"\"{id}\" is not a usable Game ID.");
                return;
            }
        }

        string name = game.DisplayName;
        if (name.Length > Iso9660Reader.MaxUlNameLength)
        {
            string? input = InputDialog.Show("Shorter Name Needed",
                $"UL format allows {Iso9660Reader.MaxUlNameLength} characters for the name:",
                GameTitleDatabase.Fit(name, Iso9660Reader.MaxUlNameLength), Iso9660Reader.MaxUlNameLength);
            if (string.IsNullOrWhiteSpace(input)) return;
            name = input.Trim();
        }

        if (Games.Any(g => !g.IsDirectIso && g.GameId.Equals(id, StringComparison.OrdinalIgnoreCase)
                           && OplCrc32.Compute(g.DisplayName) == OplCrc32.Compute(name)))
        {
            ShowError($"A UL game named \"{name}\" with ID {id} already exists.");
            return;
        }

        var sourceInfo = new FileInfo(source);
        long size = sourceInfo.Length;
        DateTime sourceWritten = sourceInfo.LastWriteTimeUtc;
        if (!HasRoomFor(usb, size)) return;

        if (MessageDialog.Show(
                $"Convert \"{name}\" to UL format (1 GiB parts)?\n\n" +
                $"This needs {LibraryVerifier.FormatSize(size)} of free space while it runs. " +
                "The ISO is only removed after the parts have been written" + (verify ? " and verified." : "."),
                "Convert to UL", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        byte chunkCount = 0;
        byte[]? sourceHash = null;
        bool checksums = SaveChecksums;
        var media = game.Media;

        IsBusy = true;
        BatchOutcome outcome;
        try
        {
            outcome = RunBatch(new[] { game },
                title: _ => name, bytes: _ => size, action: _ => "Splitting", verify,
                work: async (_, progress, ct) =>
                {
                    chunkCount = await IsoSplitterService.SplitAsync(source, usb, name, id, progress, ct, verify,
                        h => { if (checksums) { StopIfDamaged(usb, game.GameId, size, h); sourceHash = h; } });
                },
                onDone: _ =>
                {
                    var entry = new GameEntry { DisplayName = name, GameId = id, ChunkCount = chunkCount, Media = media };
                    try
                    {
                        UlCfgService.AppendEntry(Path.Combine(usb, "ul.cfg"), entry);
                    }
                    catch
                    {
                        try { IsoSplitterService.DeleteChunks(usb, name, id, chunkCount); } catch { }
                        throw;
                    }
                    if (sourceHash != null) ChecksumStore.RecordIfAbsent(usb, id, size, sourceHash);

                    // Remove the ISO only if it is still the file that was converted.
                    var now = new FileInfo(source);
                    if (now.Exists && now.Length == size && now.LastWriteTimeUtc == sourceWritten)
                        File.Delete(source);
                    else
                        throw new IOException("The ISO changed while it was being converted, so it was left in place next to the new UL copy.");
                });
        }
        finally
        {
            IsBusy = false;
        }

        ReportOutcome(outcome, "Converted", "converted");
        _ = LoadGamesAsync(g => !g.IsDirectIso && g.GameId.Equals(id, StringComparison.OrdinalIgnoreCase) && g.DisplayName == name);
    }

    private bool HasRoomFor(string usb, long size)
    {
        long needed = size + SpaceMargin;
        long? free = IsoSplitterService.GetFreeSpace(usb);
        if (free == null || free >= needed) return true;

        MessageDialog.Show(
            $"Not enough free space on the target drive.\n\nNeeded: {LibraryVerifier.FormatSize(needed)}\nAvailable: {LibraryVerifier.FormatSize(free.Value)}",
            "Not Enough Space", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>Switches a game between CD and DVD, for the cases detection gets wrong.</summary>
    private void ChangeMedia()
    {
        var game = SelectedGame;
        if (game == null) return;

        var newMedia = game.Media == MediaType.CD ? MediaType.DVD : MediaType.CD;

        try
        {
            if (game.IsDirectIso)
            {
                // OPL takes the media type of an ISO from the folder it is in.
                string from = Path.Combine(UsbPath, IsoSplitterService.FolderFor(game.Media), game.IsoFileName!);
                string toDir = Path.Combine(UsbPath, IsoSplitterService.FolderFor(newMedia));
                string to = Path.Combine(toDir, game.IsoFileName!);
                if (File.Exists(to))
                    throw new IOException($"A file with this name already exists in the {IsoSplitterService.FolderFor(newMedia)} folder.");
                Directory.CreateDirectory(toDir);
                File.Move(from, to);
            }
            else
            {
                if (!UlCfgService.SetMedia(Path.Combine(UsbPath, "ul.cfg"), game.GameId, game.DisplayName, newMedia))
                    throw new IOException("The game is no longer listed in ul.cfg. Press Refresh (F5).");
            }

            game.Media = newMedia;
            UpdateStats();
            StatusText = $"\"{game.DisplayName}\" is now marked as {newMedia}.";
        }
        catch (Exception ex)
        {
            ShowError($"Error changing the media type: {ex.Message}");
        }
    }

    private void OpenLocation()
    {
        var game = SelectedGame;
        if (game == null) return;

        string path = game.IsDirectIso
            ? Path.Combine(UsbPath, IsoSplitterService.FolderFor(game.Media), game.IsoFileName!)
            : Path.Combine(UsbPath, IsoSplitterService.ChunkFileName(game.DisplayName, game.GameId, 0));

        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{UsbPath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    // ------------------------------------------------------------------
    // Artwork
    // ------------------------------------------------------------------

    private void UploadCover()
    {
        var game = SelectedGame;
        if (game == null || !HasUsbPath) return;
        var dialog = new OpenFileDialog
        {
            Title = "Select Cover Art",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All files|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            ArtService.SaveCustomCover(dialog.FileName, game.GameId, UsbPath);
            game.LoadCover(UsbPath);
            game.RefreshArt(UsbPath);
            StatusText = $"Custom cover saved for {game.DisplayName}.";
        }
        catch (Exception ex) { ShowError($"Could not save the cover art:\n{ex.Message}"); }
    }

    private void DownloadArt()
    {
        var game = SelectedGame;
        if (game == null) return;

        if (!Iso9660Reader.IsStandardSerial(game.GameId))
        {
            StatusText = "Artwork is only available for standard IDs such as SLUS_202.65.";
            return;
        }

        _ = DownloadArtAsync(new[] { game }, ArtService.AllTypes);
    }

    private void DownloadMissingArt(ArtType[] types)
    {
        _ = DownloadArtAsync(Games.ToList(), types);
    }

    /// <summary>
    /// Downloads missing artwork for the given games, a few files at a time.
    /// Runs in the background with a Cancel link in the status bar.
    /// </summary>
    private async Task DownloadArtAsync(IReadOnlyList<GameEntryViewModel> games, ArtType[] types)
    {
        string usb = UsbPath;
        var ids = games.Select(g => g.GameId).Where(Iso9660Reader.IsStandardSerial)
                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var jobs = (from id in ids
                    from type in types
                    where !File.Exists(Path.Combine(usb, "ART", $"{id.ToUpperInvariant()}_{ArtService.OplSuffix(type)}.png"))
                    select (id, type)).ToList();

        if (jobs.Count == 0)
        {
            StatusText = ids.Count == 0 ? "No games with a standard ID to get artwork for." : "All artwork is already there.";
            return;
        }

        var cts = _backgroundCts = new CancellationTokenSource();
        OnPropertyChanged(nameof(CanCancelBackground));
        IsBusy = true;

        int done = 0, found = 0;
        try
        {
            var report = new Progress<int>(_ => StatusText = $"Downloading artwork: {done} of {jobs.Count} checked, {found} found...");
            StatusText = $"Downloading artwork for {ids.Count} game(s)...";

            await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cts.Token },
                async (job, ct) =>
                {
                    string? path = await ArtService.DownloadAsync(job.id, usb, job.type, ct);
                    if (path != null) Interlocked.Increment(ref found);
                    ((IProgress<int>)report).Report(Interlocked.Increment(ref done));
                });

            StatusText = $"Artwork: {found} file(s) downloaded, {jobs.Count - found} not available.";
        }
        catch (OperationCanceledException)
        {
            StatusText = $"Artwork download cancelled after {found} file(s).";
        }
        catch (Exception ex)
        {
            StatusText = $"Error downloading artwork: {ex.Message}";
        }
        finally
        {
            _backgroundCts = null;
            OnPropertyChanged(nameof(CanCancelBackground));
            IsBusy = false;
        }

        if (usb != UsbPath) return;
        var affected = games.Where(g => Games.Contains(g)).ToList();
        _ = Task.Run(() => { foreach (var g in affected) { try { g.LoadCover(usb); } catch { } } });
        try { SelectedGame?.RefreshArt(usb); } catch { }
    }

    // ------------------------------------------------------------------
    // Verify
    // ------------------------------------------------------------------

    private void VerifyLibrary()
    {
        var dlg = new VerifyDialog(UsbPath) { Owner = Application.Current.MainWindow };
        dlg.ShowDialog();
        if (dlg.MadeChanges)
            _ = LoadGamesAsync();
    }

    /// <summary>
    /// Called with the checksum of a game that is being converted. Converting
    /// damaged data would only hide the damage, so it stops here instead.
    /// </summary>
    private static void StopIfDamaged(string usb, string gameId, long size, byte[] hash)
    {
        if (ChecksumStore.Contradicts(usb, gameId, size, hash))
            throw new IOException(
                "The data of this game no longer equals the checksum that was saved for it, so it is damaged. " +
                "Delete it and add it again from your original ISO.");
    }

    // ------------------------------------------------------------------
    // Check game data
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the chosen games in full and compares each with the checksum
    /// saved for it. Games that have none yet get one.
    /// </summary>
    private void CheckGameData(IReadOnlyList<GameEntryViewModel> games, bool askFirst)
    {
        if (games.Count == 0) return;
        string usb = UsbPath;
        long total = games.Sum(g => g.SizeBytes);

        if (askFirst && MessageDialog.Show(
                $"Read all {games.Count} game(s), {LibraryVerifier.FormatSize(total)}, and compare them with their saved checksums?\n\n" +
                "This finds data that has gone bad on the drive since a game was added. It changes nothing on the drive " +
                "except saving a checksum for games that do not have one yet. On a USB 2.0 stick, expect up to a minute per GiB.",
                "Check Game Data", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var idCounts = Games.GroupBy(g => g.GameId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var results = new Dictionary<GameEntryViewModel, DataCheckResult>();

        IsBusy = true;
        BatchOutcome outcome;
        try
        {
            StatusText = $"Checking {games.Count} game(s)...";
            outcome = RunBatch(games,
                title: g => g.DisplayName, bytes: g => g.SizeBytes, action: _ => "Checking", verify: false,
                work: async (g, progress, ct) =>
                {
                    var result = await GameDataChecker.CheckAsync(usb, g.Model, idCounts.GetValueOrDefault(g.GameId, 1) <= 1, progress, ct);
                    lock (results) results[g] = result;
                },
                onDone: _ => { });
        }
        finally
        {
            IsBusy = false;
        }

        var damaged = results.Where(r => r.Value.Status == DataCheckStatus.Damaged).ToList();
        int matched = results.Count(r => r.Value.Status == DataCheckStatus.Match);
        var recorded = results.Where(r => r.Value.Status == DataCheckStatus.Recorded).ToList();
        int notSaved = recorded.Count(r => r.Value.Detail != "Checksum saved.");

        static string Label(GameEntryViewModel g) => g.GameId.Length > 0 ? $"{g.DisplayName} ({g.GameId})" : g.DisplayName;

        var text = new System.Text.StringBuilder();
        text.Append($"Checked {results.Count} of {games.Count} game(s).");
        if (outcome.Cancelled) text.Append(" The check was cancelled.");
        text.Append("\n");
        if (matched > 0)
            text.Append(matched == 1 ? "\n1 game matches its saved checksum." : $"\n{matched} games match their saved checksums.");
        if (recorded.Count - notSaved > 0)
            text.Append(recorded.Count - notSaved == 1
                ? "\n1 game had no checksum yet. It is saved now, so damage from today on will be found."
                : $"\n{recorded.Count - notSaved} games had no checksum yet. They are saved now, so damage from today on will be found.");
        if (notSaved > 0)
            text.Append($"\n{notSaved} game(s) had no checksum yet, and none could be saved to the drive.");
        if (damaged.Count > 0)
        {
            text.Append($"\n\nDAMAGED ({damaged.Count}):");
            foreach (var d in damaged) text.Append($"\n• {Label(d.Key)}\n   {d.Value.Detail}");
            text.Append("\n\nA damaged game has to be deleted and added again from your original ISO. If it keeps happening, the drive is failing.");
        }
        if (outcome.Failures.Count > 0)
        {
            text.Append($"\n\nCOULD NOT BE READ ({outcome.Failures.Count}):");
            foreach (var f in outcome.Failures) text.Append($"\n• {f.Title}\n   {f.Error}");
        }

        var status = new List<string> { $"Checked {results.Count} of {games.Count} game(s)" };
        if (damaged.Count > 0) status.Add($"{damaged.Count} damaged");
        if (outcome.Failures.Count > 0) status.Add($"{outcome.Failures.Count} unreadable");
        if (damaged.Count == 0 && outcome.Failures.Count == 0 && !outcome.Cancelled) status.Add("no damage found");
        if (outcome.Cancelled) status.Add("cancelled");
        StatusText = string.Join(" · ", status);

        bool bad = damaged.Count > 0 || outcome.Failures.Count > 0;
        MessageDialog.Show(text.ToString().Replace("\n\n\n", "\n\n"), "Check Game Data", MessageBoxButton.OK, bad ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private static void ShowError(string message)
    {
        MessageDialog.Show(message, "PS2 ISO Manager", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}

/// <summary>What the import queue needs to know about the target drive.</summary>
public class ImportContext
{
    public string UsbPath { get; set; } = string.Empty;
    public long? FreeSpace { get; set; }
    public string? FileSystem { get; set; }
    public long MaxFileSize { get; set; }
    public bool Verify { get; set; }
    public IReadOnlyList<GameEntryViewModel> Existing { get; set; } = Array.Empty<GameEntryViewModel>();
}
