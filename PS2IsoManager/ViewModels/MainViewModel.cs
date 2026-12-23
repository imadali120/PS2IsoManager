using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using PS2IsoManager.Views;

namespace PS2IsoManager.ViewModels;

public class MainViewModel : ViewModelBase
{
    private const long Fat32MaxFileSize = 4_294_967_295; // 4 GiB - 1
    private static readonly Regex IsoFileNameRegex = new(@"^([A-Z]{4}_\d{3}\.\d{2})\.(.+)\.iso$", RegexOptions.IgnoreCase);

    private string _usbPath = string.Empty;
    private GameEntryViewModel? _selectedGame;
    private string _statusText = "Ready";
    private bool _isBusy;
    private bool _preferUlFormat;

    public MainViewModel()
    {
        Games = new ObservableCollection<GameEntryViewModel>();
        Games.CollectionChanged += (_, _) => RefreshStats();

        SelectFolderCommand = new RelayCommand(SelectFolder);
        AddGameCommand = new RelayCommand(AddGame, () => !IsBusy && !string.IsNullOrEmpty(UsbPath));
        DeleteGameCommand = new RelayCommand(DeleteGame, () => !IsBusy && SelectedGame != null);
        RenameGameCommand = new RelayCommand(RenameGame, () => !IsBusy && SelectedGame != null);
        DownloadArtCommand = new RelayCommand(DownloadArt, () => !IsBusy && SelectedGame != null);
        DownloadAllArtCommand = new RelayCommand(DownloadAllArt, () => !IsBusy && Games.Count > 0);
        RefreshCommand = new RelayCommand(Refresh, () => !IsBusy && !string.IsNullOrEmpty(UsbPath));

        _preferUlFormat = LoadPreferUlFormat();

        // Try to restore last path
        string? lastPath = LoadLastPath();
        if (!string.IsNullOrEmpty(lastPath) && Directory.Exists(lastPath))
        {
            UsbPath = lastPath;
            LoadGames();
        }
    }

    public ObservableCollection<GameEntryViewModel> Games { get; }

    public string UsbPath
    {
        get => _usbPath;
        set
        {
            if (SetProperty(ref _usbPath, value))
                OnPropertyChanged(nameof(HasUsbPath));
        }
    }

    public bool HasUsbPath => !string.IsNullOrEmpty(UsbPath);

    public GameEntryViewModel? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (SetProperty(ref _selectedGame, value))
                OnPropertyChanged(nameof(HasSelectedGame));
        }
    }

    public bool HasSelectedGame => SelectedGame != null;

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    /// <summary>
    /// When set, every added game is split into UL (USBExtreme) format, even
    /// ISOs small enough to be copied as-is to the DVD/CD folder.
    /// </summary>
    public bool PreferUlFormat
    {
        get => _preferUlFormat;
        set
        {
            if (SetProperty(ref _preferUlFormat, value))
                SavePreferUlFormat(value);
        }
    }

    public int CdCount => Games.Count(g => g.Media == Models.MediaType.CD);
    public int DvdCount => Games.Count(g => g.Media == Models.MediaType.DVD);
    public int TotalParts => Games.Sum(g => (int)g.ChunkCount);
    public string EstimatedSize
    {
        get
        {
            double sizeGiB = TotalParts; // Each part is ~1 GiB
            return sizeGiB < 1 ? "0 GiB" : $"~{sizeGiB:F0} GiB";
        }
    }

    private void RefreshStats()
    {
        OnPropertyChanged(nameof(CdCount));
        OnPropertyChanged(nameof(DvdCount));
        OnPropertyChanged(nameof(TotalParts));
        OnPropertyChanged(nameof(EstimatedSize));
    }

    public ICommand SelectFolderCommand { get; }
    public ICommand AddGameCommand { get; }
    public ICommand DeleteGameCommand { get; }
    public ICommand RenameGameCommand { get; }
    public ICommand DownloadArtCommand { get; }
    public ICommand DownloadAllArtCommand { get; }
    public ICommand RefreshCommand { get; }

    private void SelectFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select USB Drive / OPL Folder"
        };
        if (dlg.ShowDialog() == true)
        {
            UsbPath = dlg.FolderName;
            SaveLastPath(UsbPath);
            LoadGames();
        }
    }

    private void LoadGames()
    {
        Games.Clear();
        SelectedGame = null;

        try
        {
            // Load ul.cfg (split) games
            string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
            var entries = UlCfgService.ReadAll(ulCfgPath);

            foreach (var entry in entries)
            {
                entry.Source = GameSource.UlCfg;
                string? coverPath = CoverArtService.FindExistingCover(entry.GameId, UsbPath);
                Games.Add(new GameEntryViewModel(entry, coverPath));
            }

            // Load direct ISO games from /DVD and /CD
            ScanIsoFolder("DVD", MediaType.DVD);
            ScanIsoFolder("CD", MediaType.CD);

            StatusText = $"Loaded {Games.Count} game(s) from {UsbPath}";
        }
        catch (Exception ex)
        {
            // Drive unplugged, ul.cfg locked, access denied...
            StatusText = $"Could not read {UsbPath}: {ex.Message}";
        }
    }

    private void ScanIsoFolder(string folderName, MediaType mediaType)
    {
        string folderPath = Path.Combine(UsbPath, folderName);
        if (!Directory.Exists(folderPath)) return;

        foreach (string filePath in Directory.EnumerateFiles(folderPath, "*.iso"))
        {
            string fileName = Path.GetFileName(filePath);
            var match = IsoFileNameRegex.Match(fileName);

            string gameId;
            string displayName;

            if (match.Success)
            {
                gameId = match.Groups[1].Value.ToUpperInvariant();
                displayName = match.Groups[2].Value;
            }
            else
            {
                // Non-OPL-named ISO — try to extract game ID from the ISO itself.
                // ISOs without a readable ID are still listed (OPL loads them
                // from the DVD/CD folder regardless), just without an ID.
                gameId = Iso9660Reader.ExtractGameId(filePath) ?? string.Empty;
                displayName = Path.GetFileNameWithoutExtension(fileName);
            }

            // Every file on the drive is listed, even when two games share an
            // ID (a mod next to the original): OPL shows both as well.
            var entry = new GameEntry
            {
                DisplayName = displayName,
                GameId = gameId,
                ChunkCount = 1,
                Media = mediaType,
                Source = GameSource.Iso,
                IsoFileName = fileName
            };

            string? coverPath = CoverArtService.FindExistingCover(gameId, UsbPath);
            Games.Add(new GameEntryViewModel(entry, coverPath));
        }
    }

    private async void AddGame()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select PS2 ISO",
            Filter = "PS2 ISO Files (*.iso)|*.iso|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() != true) return;

        foreach (string isoPath in dlg.FileNames)
        {
            await AddSingleGame(isoPath);
        }
    }

    public Task AddSingleGame(string isoPath)
    {
        try
        {
            AddSingleGameCore(isoPath);
        }
        catch (Exception ex)
        {
            // e.g. the source file or the drive vanished between two prompts
            IsBusy = false;
            MessageBox.Show($"Error adding game: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText = "Add did not complete.";
        }
        return Task.CompletedTask;
    }

    private Task AddSingleGameCore(string isoPath)
    {
        if (IsBusy || string.IsNullOrEmpty(UsbPath)) return Task.CompletedTask;

        var fileInfo = new FileInfo(isoPath);
        if (!fileInfo.Exists)
        {
            MessageBox.Show($"File not found:\n{isoPath}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return Task.CompletedTask;
        }
        if (!Directory.Exists(UsbPath))
        {
            MessageBox.Show($"The target folder is not available:\n{UsbPath}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return Task.CompletedTask;
        }

        // ISOs that fit on FAT32 are copied as-is unless the user asked for
        // UL format; anything larger has to be split.
        bool useDirectCopy = fileInfo.Length <= Fat32MaxFileSize && !PreferUlFormat;

        // Extract game ID
        string? gameId = Iso9660Reader.ExtractGameId(isoPath);
        if (gameId == null)
        {
            string message = useDirectCopy
                ? "Could not read a Game ID from this ISO.\nEnter one (e.g. SLUS_202.65), or leave it empty to copy the ISO as it is (OPL will only list it if it can read the disc itself):"
                : "Could not read a Game ID from this ISO.\nUL format needs the boot file name as ID (e.g. SLUS_202.65):";

            while (true)
            {
                string? input = PromptForInput("Game ID Not Found", message, maxLength: Iso9660Reader.MaxGameIdLength);
                if (input == null) return Task.CompletedTask; // cancelled
                input = input.Trim().ToUpperInvariant();

                if (input.Length == 0 && useDirectCopy)
                {
                    gameId = string.Empty; // OPL reads the ID from the disc itself
                    break;
                }
                if (Iso9660Reader.IsUsableGameId(input))
                {
                    gameId = input;
                    break;
                }

                MessageBox.Show(
                    $"\"{input}\" is not a usable Game ID.\nUse up to {Iso9660Reader.MaxGameIdLength} letters, digits, '_' or '.' without spaces.",
                    "Invalid Game ID", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Same ID as an existing game: usually a duplicate, but a mod shares
        // the ID of the game it is based on, so let the user decide.
        var sameId = gameId.Length > 0
            ? Games.FirstOrDefault(g => g.GameId.Equals(gameId, StringComparison.OrdinalIgnoreCase))
            : null;
        if (sameId != null)
        {
            var answer = MessageBox.Show(
                $"A game with ID {gameId} is already on this drive:\n\"{sameId.DisplayName}\"\n\nAdd this one as well (e.g. a modded version)? It needs a different name.",
                "Same Game ID", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return Task.CompletedTask;
        }

        string defaultName = Path.GetFileNameWithoutExtension(isoPath);
        if (defaultName.Length > 32) defaultName = defaultName.Substring(0, 32);

        string? displayName = PromptForInput("Game Name",
            $"Enter display name for the game (max 32 characters):", defaultName);
        if (string.IsNullOrWhiteSpace(displayName)) return Task.CompletedTask;
        displayName = displayName.Trim();
        if (displayName.Length > 32) displayName = displayName.Substring(0, 32).TrimEnd();
        if (useDirectCopy)
            displayName = IsoSplitterService.SanitizeFileNamePart(displayName);

        // UL chunks are named after the game name and ID, so that pair must be unique
        if (!useDirectCopy && Games.Any(g => !g.IsDirectIso
                && g.GameId.Equals(gameId, StringComparison.OrdinalIgnoreCase)
                && OplCrc32.Compute(g.DisplayName) == OplCrc32.Compute(displayName)))
        {
            MessageBox.Show($"\"{displayName}\" ({gameId}) already exists. Choose a different name.", "Duplicate",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }

        // Make sure it fits before writing gigabytes (plus a little room for
        // ul.cfg and file system overhead)
        const long SpaceMargin = 4 * 1024 * 1024;
        long needed = fileInfo.Length + SpaceMargin;
        long? freeSpace = IsoSplitterService.GetFreeSpace(UsbPath);
        if (freeSpace != null && freeSpace < needed)
        {
            MessageBox.Show(
                $"Not enough free space on the target drive.\n\nNeeded: {FormatSize(needed)}\nAvailable: {FormatSize(freeSpace.Value)}",
                "Not Enough Space", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }

        // Detect media type
        var mediaType = Iso9660Reader.DetectMediaType(isoPath);

        string usbPath = UsbPath;
        string? isoFileName = null;
        byte chunkCount = 0;

        IsBusy = true;
        bool completed;
        try
        {
            if (useDirectCopy)
            {
                StatusText = $"Copying {Path.GetFileName(isoPath)}...";
                completed = RunWithProgress($"Copying: {displayName}", "Error copying ISO",
                    async (progress, status, ct) =>
                    {
                        isoFileName = await IsoSplitterService.CopyIsoAsync(
                            isoPath, usbPath, displayName, gameId, mediaType, progress, ct, status);
                    });
            }
            else
            {
                StatusText = $"Splitting {Path.GetFileName(isoPath)}...";
                completed = RunWithProgress($"Splitting: {displayName}", "Error splitting ISO",
                    async (progress, status, ct) =>
                    {
                        chunkCount = await IsoSplitterService.SplitAsync(
                            isoPath, usbPath, displayName, gameId, progress, ct, status);
                    });
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (!completed)
        {
            // The services remove their own partial files on cancel/failure.
            StatusText = useDirectCopy ? "Copy did not complete." : "Split did not complete.";
            return Task.CompletedTask;
        }

        GameEntry entry;

        if (useDirectCopy)
        {
            entry = new GameEntry
            {
                DisplayName = displayName,
                GameId = gameId,
                ChunkCount = 1,
                Media = mediaType,
                Source = GameSource.Iso,
                IsoFileName = isoFileName
            };
            // No ul.cfg entry for direct ISOs
        }
        else
        {
            entry = new GameEntry
            {
                DisplayName = displayName,
                GameId = gameId,
                ChunkCount = chunkCount,
                Media = mediaType,
                Source = GameSource.UlCfg
            };

            try
            {
                UlCfgService.AppendEntry(Path.Combine(usbPath, "ul.cfg"), entry);
            }
            catch (Exception ex)
            {
                // Chunks without a ul.cfg entry are invisible to OPL; remove them.
                try { IsoSplitterService.DeleteChunks(usbPath, displayName, gameId, chunkCount); } catch { }
                MessageBox.Show($"Error updating ul.cfg: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText = "Split did not complete.";
                return Task.CompletedTask;
            }
        }

        // Add to UI
        string? coverPath = CoverArtService.FindExistingCover(gameId, usbPath);
        var vm = new GameEntryViewModel(entry, coverPath);
        Games.Add(vm);
        SelectedGame = vm;

        string action = useDirectCopy ? "Copied" : "Split";
        string detail = useDirectCopy ? "ISO" : $"{chunkCount} part(s)";
        string idText = gameId.Length > 0 ? $" ({gameId})" : string.Empty;
        StatusText = $"{action}: {displayName}{idText} - {detail}";
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a background thread behind a modal
    /// progress dialog. Returns true only if the work ran to completion.
    /// </summary>
    private static bool RunWithProgress(string message, string errorTitle,
        Func<IProgress<double>, IProgress<string>, CancellationToken, Task> work)
    {
        var dlg = new ProgressDialog { Owner = Application.Current.MainWindow };
        dlg.SetMessage(message);

        var progress = new Progress<double>(dlg.UpdateProgress);
        var status = new Progress<string>(dlg.SetMessage);
        bool completed = false;

        dlg.Loaded += async (_, _) =>
        {
            try
            {
                var ct = dlg.CancellationToken;
                await Task.Run(() => work(progress, status, ct));
                completed = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                MessageBox.Show(dlg, $"{errorTitle}: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            dlg.CloseDialog();
        };

        dlg.ShowDialog();
        return completed;
    }

    private static string FormatSize(long bytes)
    {
        double gib = bytes / (1024.0 * 1024 * 1024);
        return gib >= 1 ? $"{gib:F2} GiB" : $"{bytes / (1024.0 * 1024):F0} MiB";
    }

    private void DeleteGame()
    {
        if (SelectedGame == null) return;

        string deleteDetail = SelectedGame.IsDirectIso
            ? "This will delete the ISO file."
            : "This will remove the ul.cfg entry and all chunk files.";

        var result = MessageBox.Show(
            $"Delete \"{SelectedGame.DisplayName}\"{(SelectedGame.GameId.Length > 0 ? $" ({SelectedGame.GameId})" : "")}?\n\n{deleteDetail}",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            if (SelectedGame.IsDirectIso)
            {
                // Delete the ISO file
                IsoSplitterService.DeleteIso(UsbPath, SelectedGame.IsoFileName!, SelectedGame.Media);
            }
            else
            {
                // Remove from ul.cfg first: if that fails nothing has been
                // touched, and if deleting a chunk fails afterwards the
                // leftovers are merely unused files, not a broken game.
                string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                UlCfgService.DeleteEntry(ulCfgPath, SelectedGame.GameId, SelectedGame.DisplayName);

                IsoSplitterService.DeleteChunks(UsbPath, SelectedGame.DisplayName,
                    SelectedGame.GameId, SelectedGame.ChunkCount);
            }

            string name = SelectedGame.DisplayName;
            Games.Remove(SelectedGame);
            SelectedGame = null;

            StatusText = $"Deleted: {name}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error deleting game: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RenameGame()
    {
        if (SelectedGame == null) return;

        string? newName = PromptForInput("Rename Game",
            "Enter new display name (max 32 characters):", SelectedGame.DisplayName);

        if (string.IsNullOrWhiteSpace(newName)) return;
        newName = newName.Trim();
        if (newName.Length > 32) newName = newName.Substring(0, 32).TrimEnd();
        if (SelectedGame.IsDirectIso)
            newName = IsoSplitterService.SanitizeFileNamePart(newName);
        if (newName == SelectedGame.DisplayName) return;

        try
        {
            string oldName = SelectedGame.DisplayName;

            if (SelectedGame.IsDirectIso)
            {
                // Rename the ISO file
                string newFileName = IsoSplitterService.BuildIsoFileName(SelectedGame.GameId, newName);
                IsoSplitterService.RenameIso(UsbPath, SelectedGame.IsoFileName!, newFileName, SelectedGame.Media);
                SelectedGame.IsoFileName = newFileName;
            }
            else
            {
                // Rename chunk files (CRC changes with name)
                IsoSplitterService.RenameChunks(UsbPath, oldName, newName,
                    SelectedGame.GameId, SelectedGame.ChunkCount);

                // Update ul.cfg; if that fails, put the chunks back so the
                // game still matches its existing entry.
                try
                {
                    string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                    if (!UlCfgService.RenameEntry(ulCfgPath, SelectedGame.GameId, oldName, newName))
                        throw new IOException("The game is no longer listed in ul.cfg. Press Refresh (F5).");
                }
                catch
                {
                    try
                    {
                        IsoSplitterService.RenameChunks(UsbPath, newName, oldName,
                            SelectedGame.GameId, SelectedGame.ChunkCount);
                    }
                    catch { }
                    throw;
                }
            }

            // Update VM
            SelectedGame.DisplayName = newName;

            StatusText = $"Renamed: \"{oldName}\" → \"{newName}\"";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error renaming game: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DownloadArt()
    {
        if (SelectedGame == null) return;

        var game = SelectedGame;
        if (game.GameId.Length == 0)
        {
            StatusText = "Cover art needs a Game ID, and this ISO has none.";
            return;
        }

        IsBusy = true;
        StatusText = $"Downloading cover art for {game.GameId}...";

        try
        {
            var statusProgress = new Progress<string>(s => StatusText = s);
            string? path = await CoverArtService.DownloadCoverAsync(game.GameId, UsbPath, statusProgress);
            if (path != null)
            {
                game.CoverPath = path;
                // Binding is directly on GameEntryViewModel.CoverPath so PropertyChanged propagates automatically
                StatusText = $"Cover art downloaded for {game.GameId}";
            }
            else
            {
                StatusText = $"No cover art found for {game.GameId}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Error downloading art: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void DownloadAllArt()
    {
        IsBusy = true;
        int downloaded = 0;
        int skipped = 0;
        int notFound = 0;

        try
        {
            // Snapshot: the list must not shift under the loop while awaiting.
            var games = Games.ToList();
            string usbPath = UsbPath;

            for (int i = 0; i < games.Count; i++)
            {
                var game = games[i];
                if (!string.IsNullOrEmpty(game.CoverPath))
                {
                    skipped++;
                    continue;
                }
                if (game.GameId.Length == 0)
                {
                    notFound++;
                    continue;
                }

                StatusText = $"Downloading art ({i + 1}/{games.Count}): {game.GameId}...";
                try
                {
                    string? path = await CoverArtService.DownloadCoverAsync(game.GameId, usbPath);
                    if (path != null)
                    {
                        game.CoverPath = path;
                        downloaded++;
                    }
                    else
                    {
                        notFound++;
                    }
                }
                catch
                {
                    notFound++; // skip failures
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        StatusText = $"Downloaded {downloaded} cover(s), {skipped} already had art, {notFound} not found";
    }

    private void Refresh()
    {
        LoadGames();
    }

    private static System.Windows.Media.Brush FindBrush(string key)
    {
        return (System.Windows.Media.Brush)Application.Current.FindResource(key);
    }

    private static string? PromptForInput(string title, string message, string defaultValue = "", int maxLength = 32)
    {
        // Simple input dialog using WPF
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize
        };

        var border = new System.Windows.Controls.Border
        {
            Background = FindBrush("BackgroundBrush"),
            CornerRadius = new CornerRadius(8),
            BorderBrush = FindBrush("BorderBrush"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8)
        };

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(24, 20, 24, 20) };
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });

        var msgBlock = new System.Windows.Controls.TextBlock
        {
            Text = message,
            Foreground = FindBrush("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        System.Windows.Controls.Grid.SetRow(msgBlock, 0);
        grid.Children.Add(msgBlock);

        var textBox = new System.Windows.Controls.TextBox
        {
            Text = defaultValue,
            MaxLength = maxLength,
            Margin = new Thickness(0, 0, 0, 16),
            SelectionStart = defaultValue.Length
        };
        System.Windows.Controls.Grid.SetRow(textBox, 1);
        grid.Children.Add(textBox);

        var btnPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var okBtn = new System.Windows.Controls.Button { Content = "OK", Padding = new Thickness(20, 6, 20, 6), Margin = new Thickness(4) };
        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = "Cancel", Padding = new Thickness(20, 6, 20, 6), Margin = new Thickness(4),
            Background = FindBrush("SurfaceBrush")
        };

        string? resultValue = null;
        okBtn.Click += (_, _) => { resultValue = textBox.Text; dlg.Close(); };
        cancelBtn.Click += (_, _) => { dlg.Close(); };
        textBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { resultValue = textBox.Text; dlg.Close(); } };
        dlg.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { resultValue = null; dlg.Close(); } };

        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(okBtn);
        System.Windows.Controls.Grid.SetRow(btnPanel, 2);
        grid.Children.Add(btnPanel);

        border.Child = grid;

        var effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = System.Windows.Media.Colors.Black,
            Opacity = 0.6,
            BlurRadius = 16,
            ShadowDepth = 2
        };
        border.Effect = effect;

        dlg.Content = border;
        dlg.Loaded += (_, _) => { textBox.Focus(); textBox.SelectAll(); };
        dlg.ShowDialog();

        return resultValue;
    }

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PS2IsoManager", "settings.txt");

    private static string FormatSettingPath =>
        Path.Combine(Path.GetDirectoryName(SettingsPath)!, "format.txt");

    private static void SavePreferUlFormat(bool value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FormatSettingPath)!);
            File.WriteAllText(FormatSettingPath, value ? "ul" : "auto");
        }
        catch { }
    }

    private static bool LoadPreferUlFormat()
    {
        try
        {
            return File.Exists(FormatSettingPath) && File.ReadAllText(FormatSettingPath).Trim() == "ul";
        }
        catch { return false; }
    }

    private static void SaveLastPath(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, path);
        }
        catch { }
    }

    private static string? LoadLastPath()
    {
        try
        {
            return File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath).Trim() : null;
        }
        catch { return null; }
    }
}
