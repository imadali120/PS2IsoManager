using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using PS2IsoManager.ViewModels;

namespace PS2IsoManager.Views;

public partial class TransferView : UserControl
{
    private const uint Fat32ClusterSize = 32 * 1024;

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpace(string rootPath, out uint sectorsPerCluster,
        out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    public static readonly DependencyProperty FooterSummaryProperty = DependencyProperty.Register(
        nameof(FooterSummary), typeof(string), typeof(TransferView), new PropertyMetadata("No folder open"));

    public string FooterSummary
    {
        get => (string)GetValue(FooterSummaryProperty);
        private set => SetValue(FooterSummaryProperty, value);
    }

    private string _transferStatus = "";
    private string TransferStatus
    {
        set
        {
            string previous = _transferStatus;
            _transferStatus = value;
            if (Library is { } library && (value.Length > 0 || library.StatusText == previous))
                library.StatusText = value.Length > 0 ? value : "Ready";
        }
    }

    private bool _busy;
    private RemovableDrivePicker.Volume[]? _drives;
    internal event Action<IReadOnlyList<RemovableDrivePicker.Volume>>? DrivesChanged;
    public bool IsBusy => _busy;
    public GameEntryViewModel? SelectedGame => RightGames.SelectedItem as GameEntryViewModel;
    public MainViewModel? SecondaryLibrary { get; private set; }
    public event EventHandler? GameSelectionChanged;

    internal void ClearSelection() => RightGames.SelectedItem = null;
    private MainViewModel? Library => DataContext as MainViewModel;

    public TransferView()
    {
        InitializeComponent();
        RightGames.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != RightGames) return;
            if (SelectedGame is { } game && RightPath.Tag is string path)
                game.RefreshArt(path);
            if (SecondaryLibrary is { } secondary) secondary.SelectedGame = SelectedGame;
            GameSelectionChanged?.Invoke(this, EventArgs.Empty);
        };
        RightGames.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
            new RoutedEventHandler(GameChecked));
        Loaded += async (_, _) =>
        {
            if (Library is { } library)
                library.PropertyChanged += LibraryPropertyChanged;
            UpdateCopyButtons();
            try { await RefreshDrives(); }
            catch (Exception ex) { TransferStatus = ex.Message; }
        };
        Unloaded += (_, _) =>
        {
            if (Library is { } library)
                library.PropertyChanged -= LibraryPropertyChanged;
        };
    }

    private void LibraryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.UsbPath) or nameof(MainViewModel.IsLoading) or nameof(MainViewModel.IsBusy))
            UpdateCopyButtons();
    }

    internal event Action<bool, bool, bool>? MainCheckedActionsChanged;

    internal void ConfigureSecondaryLibrary(MainViewModel primary)
    {
        var secondary = primary.CreateSecondaryLibrary();
        SecondaryLibrary = secondary;
        secondary.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.SelectedGame):
                    if (RightGames.SelectedItem != secondary.SelectedGame)
                        RightGames.SelectedItem = secondary.SelectedGame;
                    break;
                case nameof(MainViewModel.IsBusy):
                    primary.IsBusy = secondary.IsBusy;
                    Controls.IsEnabled = !secondary.IsBusy;
                    break;
                case nameof(MainViewModel.StatusText):
                    primary.StatusText = secondary.StatusText;
                    break;
                case nameof(MainViewModel.LibrarySummary):
                    FooterSummary = secondary.HasUsbPath ? secondary.LibrarySummary : "No folder open";
                    UpdateCopyButtons();
                    break;
                case nameof(MainViewModel.StorageSummary):
                    RightStorage.Text = secondary.StorageSummary;
                    break;
            }
        };
    }

    internal void UpdateCopyButtons()
    {
        bool ready = Library is { HasUsbPath: true, IsLoading: false, IsBusy: false } &&
            RightPath.Tag is string secondary &&
            !string.Equals(Path.TrimEndingDirectorySeparator(Library.UsbPath),
                Path.TrimEndingDirectorySeparator(secondary), StringComparison.OrdinalIgnoreCase);
        CopyLeftButton.IsEnabled = MoveLeftButton.IsEnabled = ready;
        MainCheckedActionsChanged?.Invoke(Library is { HasUsbPath: true } library &&
            library.Games.Any(game => game.MoveSelected), ready, Library?.IsBusy == true || Library?.IsLoading == true);
        UpdateDeleteButtons();
    }

    private static IEnumerable<GameEntryViewModel> Rows(ListBox list) =>
        list.ItemsSource as IEnumerable<GameEntryViewModel> ?? Enumerable.Empty<GameEntryViewModel>();

    private static (GameSource Source, MediaType Media, string Id, string Name) CheckKey(GameEntryViewModel row) =>
        (row.Model.Source, row.Media, row.GameId, row.IsDirectIso ? row.IsoFileName ?? "" : row.DisplayName);

    private async Task RefreshDrives()
    {
        var drives = await Task.Run(() => DriveInfo.GetDrives()
            .Where(drive => drive.DriveType == DriveType.Removable && drive.IsReady)
            .Select(drive =>
            {
                try
                {
                    return new RemovableDrivePicker.Volume(drive.Name, drive.DriveFormat, FormatStorage(drive.Name));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new RemovableDrivePicker.Volume(drive.Name, "Unknown format", "Storage information unavailable");
                }
            }).OrderBy(drive => drive.Name).ToArray());
        if (_drives != null && _drives.SequenceEqual(drives)) return;
        _drives = drives;
        RightPlaceholder.SetDrives(drives);
        DrivesChanged?.Invoke(drives);
    }


    private async void OpenRemovable(object? sender, string path)
    {
        await RunAsync(async () =>
        {
            await LoadPane(path, RightPath, RightGames);
            TransferStatus = "";
        });
    }

    internal async void FormatRemovable(object? sender, string root)
    {
        await RunAsync(async () =>
        {
            var drive = new DriveInfo(root);
            if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
                root[2] != Path.DirectorySeparatorChar || drive.DriveType != DriveType.Removable || !drive.IsReady)
                throw new IOException("The selected removable volume is unavailable.");

            string label = drive.VolumeLabel;
            long size = drive.TotalSize;
            string format = drive.DriveFormat;
            var answer = MessageDialog.Show(Window.GetWindow(this),
                $"Quick format {root} ({label}, {LibraryVerifier.FormatSize(size)}, {format}) as FAT32 with 32 KiB clusters?\n\n" +
                "This erases all files on that volume. Windows will ask for administrator permission and may prompt for confirmation in its console.",
                "Format Removable Drive", MessageBoxButton.YesNo, MessageBoxImage.Warning, defaultToDecline: true);
            if (answer != MessageBoxResult.Yes) return;

            drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Removable || !drive.IsReady || drive.TotalSize != size ||
                drive.VolumeLabel != label || drive.DriveFormat != format)
                throw new IOException("The selected volume changed. Refresh the drive list and try again.");

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory
            };
            // Elevate cmd.exe, since the shell cannot elevate format.com directly.
            start.ArgumentList.Add("/d");
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("format.com");
            start.ArgumentList.Add(root[..2]);
            start.ArgumentList.Add("/FS:FAT32");
            start.ArgumentList.Add("/A:32K");
            start.ArgumentList.Add("/Q");
            start.ArgumentList.Add("/V:OPL");

            TransferStatus = $"Waiting for Windows to format {root}…";
            using var process = Process.Start(start) ?? throw new IOException("Windows Format could not start.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new IOException($"Windows Format did not complete (exit code {process.ExitCode}). Large FAT32 volumes require Windows with extended FAT32 formatting support.");
            drive = new DriveInfo(root);
            if (!drive.IsReady || !drive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Could not confirm FAT32 on {root}.");

            await RefreshDrives();
            await RefreshPane(RightPath, RightGames, RightPlaceholder);
            if (Library is { HasUsbPath: true } library &&
                string.Equals(Path.GetPathRoot(library.UsbPath), root, StringComparison.OrdinalIgnoreCase))
                await library.LoadGamesAsync();
            UpdateCopyButtons();
            UpdateDeleteButtons();
            if (!GetDiskFreeSpace(root, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _) ||
                (ulong)sectorsPerCluster * bytesPerSector != Fat32ClusterSize)
                throw new IOException($"{root} is FAT32, but its 32 KiB cluster size could not be verified.");
            TransferStatus = $"Formatted {root} as FAT32 with 32 KiB clusters.";
        });
    }

    internal async void RefreshPanes(object? sender, EventArgs e)
    {
        await RunAsync(async () =>
        {
            await RefreshDrives();
            await RefreshPane(RightPath, RightGames, RightPlaceholder);
            UpdateCopyButtons();
            UpdateDeleteButtons();
            TransferStatus = "";
        });
    }

    private async Task RefreshPane(TextBlock label, ListBox list, FrameworkElement placeholder)
    {
        if (label.Tag is not string path) return;
        if (Directory.Exists(path))
        {
            await LoadPane(path, label, list);
            return;
        }
        CloseRightFolder();
    }

    private static void ApplyFilter(ListBox? list, LibrarySearchBox? search, Button? sort)
    {
        if (list?.ItemsSource is not { } items || search == null || sort == null) return;
        string query = search.Text.Trim();
        if (CollectionViewSource.GetDefaultView(items) is not ListCollectionView view) return;
        using (view.DeferRefresh())
        {
            view.Filter = item => item is GameEntryViewModel game &&
                (game.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 game.GameId.Contains(query, StringComparison.OrdinalIgnoreCase));
            view.CustomSort = new MainViewModel.GameComparer(sort.Tag as string ?? "Name");
        }
    }

    private void SortButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        foreach (var (label, mode) in new[]
        {
            ("Name", "Name"), ("Game ID", "ID"), ("Size (largest first)", "Size"),
            ("Format", "Format"), ("Media", "Media")
        })
        {
            var option = new MenuItem { Header = label };
            option.Click += (_, _) =>
            {
                button.Tag = mode;
                button.Content = $"Sort: {mode}";
                ApplyFilter(RightGames, RightSearch, RightSort);
            };
            menu.Items.Add(option);
        }
        menu.IsOpen = true;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || Library?.IsBusy == true) return;
        var library = Library;
        string previousStatus = _transferStatus;
        _busy = true;
        if (library != null) library.IsBusy = true;
        Controls.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { TransferStatus = ex.Message; }
        finally
        {
            _busy = false;
            if (library != null)
            {
                library.IsBusy = false;
                if (_transferStatus.Length > 0 && _transferStatus != previousStatus)
                    library.StatusText = _transferStatus;
            }
            Controls.IsEnabled = true;
            UpdateCopyButtons();
        }
    }

    private async Task LoadPane(string path, TextBlock label, ListBox list)
    {
        var (games, storage) = await Task.Run(() =>
        {
            if (!Directory.Exists(path)) throw new IOException($"Folder unavailable: {path}");
            var rows = LibraryScanner.Scan(path).OrderBy(entry => entry.DisplayName).Select(entry =>
            {
                var game = new GameEntryViewModel(entry);
                game.LoadCover(path);
                return game;
            }).ToList();
            return (rows, FormatStorage(path));
        });
        if (SecondaryLibrary is { } secondary)
        {
            secondary.SetLibraryRows(path, games);
            list.ItemsSource = secondary.Games;
        }
        else list.ItemsSource = games;
        FooterSummary = $"{path} · {games.Count} game(s) · {LibraryVerifier.FormatSize(games.Sum(game => game.SizeBytes))}";
        ApplyFilter(list, RightSearch, RightSort);
        label.Text = path;
        label.ToolTip = path;
        RightStorage.Text = storage;
        RightStorage.Visibility = Visibility.Visible;
        RightFolderInfo.Visibility = Visibility.Visible;
        label.Tag = path;
        list.Visibility = Visibility.Visible;
        RightPlaceholder.Visibility = Visibility.Collapsed;
        RightFolderButton.Content = "Close Folder";
        RightLibraryActions.Visibility = Visibility.Visible;
        UpdateCopyButtons();
        UpdateDeleteButtons();
    }

    internal static string FormatStorage(string path)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            return $"{LibraryVerifier.FormatSize(drive.TotalSize)} total · " +
                   $"{LibraryVerifier.FormatSize(drive.AvailableFreeSpace)} available";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Storage information unavailable";
        }
    }

    private async Task OpenPane(TextBlock label, ListBox list)
    {
        var picker = new OpenFolderDialog { Title = "Open OPL Folder" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        TransferStatus = "Reading library…";
        await RunAsync(async () =>
        {
            await LoadPane(picker.FolderName, label, list);
            TransferStatus = "";
        });
    }

    internal async Task Transfer(bool intoMainLibrary, bool move)
    {
        if (Library is not { HasUsbPath: true, IsLoading: false, IsBusy: false } library ||
            RightPath.Tag is not string secondary) return;
        string source = intoMainLibrary ? secondary : library.UsbPath;
        string destination = intoMainLibrary ? library.UsbPath : secondary;
        IEnumerable<GameEntryViewModel> rows = intoMainLibrary ? Rows(RightGames) : library.Games;
        var checkedRows = rows.Where(row => row.MoveSelected).ToArray();
        var games = checkedRows.Select(row => row.Model).ToArray();
        if (games.Length == 0 || SameFolder(source, destination)) return;
        string action = move ? "Move" : "Copy";
        string completed = move ? "Moved" : "Copied";
        string working = move ? "Moving" : "Copying";
        string warning = move ? "\n\nOriginal game files will be removed after each successful copy." : "";
        if (MessageDialog.Show(Window.GetWindow(this), $"{action} {games.Length} game(s) and their artwork to {destination}?{warning}",
            $"{action} Games", MessageBoxButton.YesNo, move ? MessageBoxImage.Warning : MessageBoxImage.Question, defaultToDecline: true) != MessageBoxResult.Yes) return;

        TransferStatus = $"{working} games…";
        await RunAsync(async () =>
        {
            IEnumerable<GameEntryViewModel> destinationRows = intoMainLibrary ? library.Games : Rows(RightGames);
            var destinationChecks = destinationRows.Where(row => row.MoveSelected).Select(CheckKey).ToHashSet();
            var dialog = new ProgressDialog { Owner = Window.GetWindow(this), Title = $"{action} Games" };
            dialog.SetBatch(games.Length, games.Sum(game => game.SizeBytes), showOverall: true);
            var progress = dialog.AsProgress();
            int copied = 0;
            dialog.Loaded += async (_, _) =>
            {
                try
                {
                    for (int index = 0; index < games.Length; index++)
                    {
                        dialog.CancellationToken.ThrowIfCancellationRequested();
                        var game = games[index];
                        dialog.BeginItem(index, game.DisplayName, game.SizeBytes, verify: false, action: working);
                        await Task.Run(() => LibraryTransfer.CopyGame(source, destination, game,
                            progress, dialog.CancellationToken, move));
                        copied++;
                    }
                    TransferStatus = $"{completed} {copied} game(s).";
                }
                catch (OperationCanceledException) when (dialog.CancellationToken.IsCancellationRequested)
                {
                    TransferStatus = $"{action} cancelled after completing {copied} game(s).";
                }
                catch (Exception ex) { TransferStatus = $"{action} stopped after {copied} completed game(s). {ex.Message}"; }
                finally { dialog.CloseDialog(); }
            };
            dialog.ShowDialog();
            foreach (var row in checkedRows) row.MoveSelected = false;
            if (intoMainLibrary || move)
                await library.LoadGamesAsync();
            if (!intoMainLibrary || move)
                await LoadPane(secondary, RightPath, RightGames);
            destinationRows = intoMainLibrary ? library.Games : Rows(RightGames);
            foreach (var row in destinationRows)
                row.MoveSelected = destinationChecks.Contains(CheckKey(row));
        });
    }

    private void GameChecked(object sender, RoutedEventArgs e) => UpdateDeleteButtons();

    private void UpdateDeleteButtons()
    {
        RightCheckedActions.IsEnabled = RightPath.Tag is string && Rows(RightGames).Any(game => game.MoveSelected)
            && Library?.IsBusy != true && Library?.IsLoading != true;
    }


    private static bool SameFolder(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second),
            StringComparison.OrdinalIgnoreCase);

    internal async Task DeleteChecked(bool fromMain)
    {
        if (Library is not { IsBusy: false, IsLoading: false } library) return;
        string? path = fromMain ? library.UsbPath : RightPath.Tag as string;
        if (string.IsNullOrWhiteSpace(path)) return;
        IEnumerable<GameEntryViewModel> rows = fromMain ? library.Games : Rows(RightGames);
        var games = rows.Where(game => game.MoveSelected).ToArray();
        if (games.Length == 0) return;
        string names = string.Join("\n", games.Take(8).Select(game => game.DisplayName));
        if (games.Length > 8) names += $"\n…and {games.Length - 8} more";
        if (MessageDialog.Show(Window.GetWindow(this),
            $"Permanently delete {games.Length} checked game(s) from {path}?\n\n{names}\n\nArtwork will be kept.",
            "Delete Checked Games", MessageBoxButton.YesNo, MessageBoxImage.Warning,
            defaultToDecline: true) != MessageBoxResult.Yes) return;

        TransferStatus = "Deleting checked games…";
        await RunAsync(async () =>
        {
            int deleted = 0;
            try
            {
                await Task.Run(() =>
                {
                    foreach (var game in games)
                    {
                        LibraryTransfer.DeleteGame(path, game.Model);
                        deleted++;
                    }
                });
                TransferStatus = $"Deleted {deleted} game(s).";
            }
            catch (Exception ex) { TransferStatus = $"Stopped after deleting {deleted} game(s). {ex.Message}"; }
            foreach (var row in games) row.MoveSelected = false;
            if (RightPath.Tag is string right && SameFolder(path, right))
                await LoadPane(right, RightPath, RightGames);
            if (SameFolder(path, library.UsbPath))
                await library.LoadGamesAsync();
        });
    }

    private async void DeleteRight(object sender, RoutedEventArgs e) => await DeleteChecked(fromMain: false);
    private void RightFilterChanged(object? sender, EventArgs e) => ApplyFilter(RightGames, RightSearch, RightSort);
    private void CloseRightFolder()
    {
        RightPath.Tag = null;
        RightPath.Text = "No folder open";
        FooterSummary = "No folder open";
        RightPath.ToolTip = null;
        RightStorage.Visibility = Visibility.Collapsed;
        RightFolderInfo.Visibility = Visibility.Collapsed;
        RightGames.ItemsSource = null;
        SecondaryLibrary?.SetLibraryRows(string.Empty, Array.Empty<GameEntryViewModel>());
        RightGames.Visibility = Visibility.Collapsed;
        RightPlaceholder.Visibility = Visibility.Visible;
        RightFolderButton.Content = "Select Folder…";
        RightLibraryActions.Visibility = Visibility.Collapsed;
        UpdateCopyButtons();
        UpdateDeleteButtons();
    }

    private async void OpenRight(object sender, RoutedEventArgs e)
    {
        if (Library?.IsBusy == true) return;
        if (RightPath.Tag is string)
        {
            CloseRightFolder();
            TransferStatus = "";
            await RunAsync(RefreshDrives);
        }
        else await OpenPane(RightPath, RightGames);
    }

    private async void AddRight(object sender, RoutedEventArgs e)
    {
        if (RightPath.Tag is not string path || Library is not { IsBusy: false, IsLoading: false } library) return;
        Controls.IsEnabled = false;
        try
        {
            await library.PickAndAddGamesAsync(path, Rows(RightGames).ToArray());
            await RunAsync(async () =>
            {
                await LoadPane(path, RightPath, RightGames);
                if (string.Equals(Path.TrimEndingDirectorySeparator(path),
                    Path.TrimEndingDirectorySeparator(library.UsbPath), StringComparison.OrdinalIgnoreCase))
                    await library.LoadGamesAsync();
            });
        }
        finally { Controls.IsEnabled = true; }
    }
    private async void CopyLeft(object sender, RoutedEventArgs e) => await Transfer(intoMainLibrary: true, move: false);
    private async void MoveLeft(object sender, RoutedEventArgs e) => await Transfer(intoMainLibrary: true, move: true);
}
