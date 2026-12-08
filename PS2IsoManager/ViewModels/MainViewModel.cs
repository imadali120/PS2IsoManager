using System.Collections.ObjectModel;
using System.IO;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using PS2IsoManager.Views;

namespace PS2IsoManager.ViewModels;

public class MainViewModel : ViewModelBase, IDisposable
{
    private const long Fat32MaxFileSize = 4_294_967_295; // 4 GiB - 1
    private static readonly Regex IsoFileNameRegex = new(@"^([A-Z]{4}[_-]\d{3}\.\d{2})\.(.+)\.iso$", RegexOptions.IgnoreCase);
    private static readonly Brush LedLiveBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
    private static readonly Brush LedListeningBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    private static readonly Brush LedWarnBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly Brush LedErrorBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly Brush LedOfflineBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);

    private readonly UdpfsServerService _udpfsServer = new();
    private readonly UdpfsTelemetryTracker _telemetryTracker = new();
    private readonly DispatcherTimer? _telemetryTimer;
    private string _usbPath = string.Empty;
    private GameEntryViewModel? _selectedGame;
    private string _statusText = "Ready";
    private bool _isBusy;
    private bool _disposed;
    private bool _isUdpfsMonitorVisible;
    private UdpfsTelemetrySample _latestTelemetry = new(
        0, 0, 0, 0, 0, 0, 0, 0,
        UdpfsTelemetryTracker.SelectChartCeiling(0),
        new double[UdpfsTelemetryTracker.HistoryCapacity],
        new double[UdpfsTelemetryTracker.HistoryCapacity]);
    private UdpfsRawTelemetrySnapshot _latestRawSnapshot;

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public MainViewModel()
    {
        Games = new ObservableCollection<GameEntryViewModel>();
        Games.CollectionChanged += (_, _) => RefreshStats();
        _udpfsServer.StatusChanged += OnUdpfsStatusChanged;

        if (Application.Current?.Dispatcher != null)
        {
            _telemetryTimer = new DispatcherTimer(DispatcherPriority.Normal, Application.Current.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _telemetryTimer.Tick += (_, _) => PollUdpfsTelemetry();
        }

        SelectFolderCommand = new RelayCommand(SelectFolder);
        AddGameCommand = new RelayCommand(AddGame, () => !IsBusy && !string.IsNullOrEmpty(UsbPath));
        DeleteGameCommand = new RelayCommand(DeleteGame, () => !IsBusy && SelectedGame != null);
        RenameGameCommand = new RelayCommand(RenameGame, () => !IsBusy && SelectedGame != null);
        DownloadArtCommand = new RelayCommand(DownloadArt, () => !IsBusy && SelectedGame != null);
        DownloadAllArtCommand = new RelayCommand(DownloadAllArt, () => !IsBusy && Games.Count > 0);
        DownloadPs2LauncherArtCommand = new RelayCommand(DownloadPs2LauncherArt, () => !IsBusy && SelectedGame != null);
        DownloadAllPs2LauncherArtCommand = new RelayCommand(DownloadAllPs2LauncherArt, () => !IsBusy && Games.Count > 0);
        RefreshCommand = new RelayCommand(Refresh, () => !IsBusy && !string.IsNullOrEmpty(UsbPath));
        ToggleUdpfsServerCommand = new RelayCommand(ToggleUdpfsServer, () => !string.IsNullOrEmpty(UsbPath) || IsUdpfsServerRunning);
        ToggleUdpfsMonitorCommand = new RelayCommand(() => IsUdpfsMonitorVisible = !IsUdpfsMonitorVisible);
        ResetUdpfsTelemetryCommand = new RelayCommand(ResetUdpfsTelemetry);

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
    public ICommand DownloadPs2LauncherArtCommand { get; }
    public ICommand DownloadAllPs2LauncherArtCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ToggleUdpfsServerCommand { get; }
    public ICommand ToggleUdpfsMonitorCommand { get; }
    public ICommand ResetUdpfsTelemetryCommand { get; }

    public bool IsUdpfsServerRunning => _udpfsServer.IsRunning;
    public string UdpfsButtonText => _udpfsServer.IsRunning ? "Stop UDPFS Server" : "Start UDPFS Server";
    public string UdpfsMonitorButtonText => IsUdpfsMonitorVisible ? "Hide Monitor" : "Monitor";
    public string UdpfsStatusBadge => _udpfsServer.StatusSummary;

    public bool IsUdpfsMonitorVisible
    {
        get => _isUdpfsMonitorVisible;
        set
        {
            if (SetProperty(ref _isUdpfsMonitorVisible, value))
            {
                OnPropertyChanged(nameof(UdpfsMonitorButtonText));
                if (value)
                    PollUdpfsTelemetry();
            }
        }
    }

    public Brush UdpfsStateLedBrush => !_latestRawSnapshot.IsRunning
        ? LedOfflineBrush
        : (string.IsNullOrEmpty(_latestRawSnapshot.ConnectedClientIp) ? LedListeningBrush : LedLiveBrush);

    public string UdpfsConnectionStateText => !_latestRawSnapshot.IsRunning
        ? "OFFLINE"
        : (string.IsNullOrEmpty(_latestRawSnapshot.ConnectedClientIp) ? "LISTENING" : "LIVE");

    public string UdpfsEndpointText
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return $"Port {UdpfsProtocol.UdpfsPort} (Stopped)";

            string pc = $"{_latestRawSnapshot.PrimaryLanIp}:{_latestRawSnapshot.Port}";
            return string.IsNullOrEmpty(_latestRawSnapshot.ConnectedClientIp)
                ? $"PC {pc}  \u2194  Waiting for PS2..."
                : $"PC {pc}  \u2194  PS2 {_latestRawSnapshot.ConnectedClientIp}";
        }
    }

    public string UdpfsActiveFileText =>
        !_latestRawSnapshot.IsRunning
            ? "Server stopped"
            : (string.IsNullOrWhiteSpace(_latestRawSnapshot.ActiveFilePath) ? "Idle" : _latestRawSnapshot.ActiveFilePath);

    public string UdpfsHandlesText =>
        _latestRawSnapshot.ActiveHandleCount == 1
            ? "1 handle"
            : $"{_latestRawSnapshot.ActiveHandleCount} handles";

    public string UdpfsLinkHealthText
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return "LINK: --";
            long retx = _telemetryTracker.GetSessionRetransmits(_latestRawSnapshot);
            if (retx == 0)
                return "LINK: CLEAN";
            long nacks = _telemetryTracker.GetSessionNacks(_latestRawSnapshot);
            long tos = _telemetryTracker.GetSessionTimeouts(_latestRawSnapshot);
            return $"RETX: {retx} ({nacks}N/{tos}T)";
        }
    }

    public Brush UdpfsLinkHealthBrush
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return LedOfflineBrush;
            long tos = _telemetryTracker.GetSessionTimeouts(_latestRawSnapshot);
            if (tos > 0)
                return LedErrorBrush;
            long retx = _telemetryTracker.GetSessionRetransmits(_latestRawSnapshot);
            return retx > 0 ? LedWarnBrush : LedLiveBrush;
        }
    }

    public string UdpfsLinkHealthTooltip
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return "UDPFS server offline.";
            long retx = _telemetryTracker.GetSessionRetransmits(_latestRawSnapshot);
            long nacks = _telemetryTracker.GetSessionNacks(_latestRawSnapshot);
            long tos = _telemetryTracker.GetSessionTimeouts(_latestRawSnapshot);
            long hits = _telemetryTracker.GetSessionCacheHits(_latestRawSnapshot);
            long misses = _telemetryTracker.GetSessionCacheMisses(_latestRawSnapshot);
            double? hitPct = _telemetryTracker.GetSessionCacheHitPercent(_latestRawSnapshot);
            double maxDiskMs = _latestRawSnapshot.MaxDiskReadMicroseconds / 1000.0;
            string cacheLine = hitPct.HasValue
                ? $"RAM Read-Ahead Cache: {hitPct.Value:F1}% ({hits} hits / {misses} misses)  |  Disk Miss Max: {maxDiskMs:F1} ms"
                : "RAM Read-Ahead Cache: 32 MiB ready (no ISO block reads yet)";
            return $"Session Packet Health\n" +
                   $"Retransmits: {retx}  |  NACKs: {nacks}  |  Timeouts: {tos}\n" +
                   $"Adaptive Pacing: {_latestRawSnapshot.PacingMicroseconds} \u00B5s/pkt  |  Chunk: {UdpfsProtocol.DmaChunkSize} B  |  Window: {UdpfsProtocol.SendWindow}\n" +
                   cacheLine;
        }
    }

    public string UdpfsCacheStatusText
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return "CACHE: --";
            double? hitPct = _telemetryTracker.GetSessionCacheHitPercent(_latestRawSnapshot);
            if (!hitPct.HasValue)
                return "CACHE: READY";
            double maxDiskMs = _latestRawSnapshot.MaxDiskReadMicroseconds / 1000.0;
            return $"CACHE: {hitPct.Value:F0}% ({maxDiskMs:F1}ms)";
        }
    }

    public string UdpfsCacheStatusTooltip
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning)
                return "UDPFS server offline.";
            long hits = _telemetryTracker.GetSessionCacheHits(_latestRawSnapshot);
            long misses = _telemetryTracker.GetSessionCacheMisses(_latestRawSnapshot);
            double? hitPct = _telemetryTracker.GetSessionCacheHitPercent(_latestRawSnapshot);
            double maxDiskMs = _latestRawSnapshot.MaxDiskReadMicroseconds / 1000.0;
            return hitPct.HasValue
                ? $"32 MiB Multi-Stream RAM Read-Ahead Cache\nHit Rate: {hitPct.Value:F1}% ({hits} hits / {misses} misses)\nWorst Foreground Disk Miss: {maxDiskMs:F2} ms"
                : "32 MiB Multi-Stream RAM Read-Ahead Cache\nWaiting for read-only ISO block reads.";
        }
    }

    public string UdpfsUptimeText
    {
        get
        {
            if (!_latestRawSnapshot.IsRunning || _latestRawSnapshot.StartedAtUtc == null)
                return "00:00:00";
            TimeSpan elapsed = DateTime.UtcNow - _latestRawSnapshot.StartedAtUtc.Value;
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;
            return elapsed.ToString(@"hh\:mm\:ss");
        }
    }

    public string UdpfsReadRateText => UdpfsTelemetryTracker.FormatRate(_latestTelemetry.ReadBytesPerSec);
    public string UdpfsReadPeakText => UdpfsTelemetryTracker.FormatRate(_latestTelemetry.PeakReadBytesPerSec);
    public string UdpfsReadTotalText => UdpfsTelemetryTracker.FormatBytes(_latestTelemetry.SessionBytesRead);
    public string UdpfsReadIopsText => $"{Math.Round(_latestTelemetry.ReadOpsPerSec):F0} ops/s";

    public string UdpfsWriteRateText => UdpfsTelemetryTracker.FormatRate(_latestTelemetry.WriteBytesPerSec);
    public string UdpfsWritePeakText => UdpfsTelemetryTracker.FormatRate(_latestTelemetry.PeakWriteBytesPerSec);
    public string UdpfsWriteTotalText => UdpfsTelemetryTracker.FormatBytes(_latestTelemetry.SessionBytesWritten);
    public string UdpfsWriteIopsText => $"{Math.Round(_latestTelemetry.WriteOpsPerSec):F0} ops/s";

    public double[] UdpfsReadHistory => _latestTelemetry.ReadHistory;
    public double[] UdpfsWriteHistory => _latestTelemetry.WriteHistory;
    public double UdpfsChartMaxBytesPerSec => _latestTelemetry.ChartMaxBytesPerSec;
    public string UdpfsTooltip
    {
        get
        {
            if (!_udpfsServer.IsRunning)
            {
                return $"Start LAN-only UDPFS server on UDP port {UdpfsProtocol.UdpfsPort} (read/write, auto-discovered by PS2 Launcher with no credentials).";
            }

            string ps2Line = string.IsNullOrEmpty(_udpfsServer.ConnectedClientIp)
                ? "PS2 Client: Waiting for discovery..."
                : $"PS2 Client: {_udpfsServer.ConnectedClientIp}";
            double servedMiB = _udpfsServer.BytesServed / (1024.0 * 1024.0);
            return $"UDPFS Server Running (LAN-only, Read/Write)\n" +
                   $"Address: {_udpfsServer.PrimaryLanIp}:{_udpfsServer.Port}\n" +
                   $"Folder: {_udpfsServer.RootFolder}\n" +
                   $"{ps2Line}\n" +
                   $"Open Handles: {_udpfsServer.ActiveHandleCount}  |  Served: {servedMiB:F1} MiB";
        }
    }

    private void ToggleUdpfsServer()
    {
        if (_udpfsServer.IsRunning)
        {
            _udpfsServer.Stop();
            _telemetryTimer?.Stop();
            PollUdpfsTelemetry();
            StatusText = "UDPFS LAN server stopped.";
            NotifyUdpfsProperties();
            return;
        }

        StartUdpfsForCurrentFolder(showErrorDialog: true);
    }

    private void StartUdpfsForCurrentFolder(bool showErrorDialog)
    {
        if (string.IsNullOrEmpty(UsbPath) || !Directory.Exists(UsbPath))
        {
            StatusText = "Select a games folder before starting the UDPFS server.";
            return;
        }

        try
        {
            _udpfsServer.Start(UsbPath, UdpfsProtocol.UdpfsPort);
            _telemetryTracker.Reset();
            IsUdpfsMonitorVisible = true;
            PollUdpfsTelemetry();
            _telemetryTimer?.Start();
            StatusText = $"UDPFS LAN server active on {_udpfsServer.PrimaryLanIp}:{_udpfsServer.Port} (sharing {UsbPath})";
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            StatusText = $"UDP port {UdpfsProtocol.UdpfsPort} is already in use by another program.";
            if (showErrorDialog)
            {
                MessageBox.Show(
                    $"Could not open UDP port {UdpfsProtocol.UdpfsPort} because another UDPFS server (such as udpfsd, PS2-Servers, or another PS2 ISO Manager window) is already using it.\n\nClose the other server and try again.",
                    "UDPFS Port In Use",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to start UDPFS server: {ex.Message}";
            if (showErrorDialog)
            {
                MessageBox.Show($"Could not start UDPFS LAN server:\n{ex.Message}", "UDPFS Server Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            NotifyUdpfsProperties();
        }
    }

    private void OnUdpfsStatusChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(NotifyUdpfsProperties);
            return;
        }
        NotifyUdpfsProperties();
    }

    private void ResetUdpfsTelemetry()
    {
        _udpfsServer.ResetReadAheadStats();
        var raw = _udpfsServer.GetTelemetrySnapshot();
        _telemetryTracker.Reset(
            raw.BytesRead,
            raw.BytesWritten,
            raw.ReadOps,
            raw.WriteOps,
            currentRetransmits: raw.Retransmits,
            currentNacks: raw.NacksReceived,
            currentTimeouts: raw.Timeouts,
            currentCacheHits: raw.CacheHits,
            currentCacheMisses: raw.CacheMisses);
        PollUdpfsTelemetry();
    }

    private void RefreshUdpfsRawMetadata()
    {
        _latestRawSnapshot = _udpfsServer.GetTelemetrySnapshot();
        OnPropertyChanged(nameof(UdpfsStateLedBrush));
        OnPropertyChanged(nameof(UdpfsConnectionStateText));
        OnPropertyChanged(nameof(UdpfsEndpointText));
        OnPropertyChanged(nameof(UdpfsActiveFileText));
        OnPropertyChanged(nameof(UdpfsHandlesText));
        OnPropertyChanged(nameof(UdpfsLinkHealthText));
        OnPropertyChanged(nameof(UdpfsLinkHealthBrush));
        OnPropertyChanged(nameof(UdpfsLinkHealthTooltip));
        OnPropertyChanged(nameof(UdpfsCacheStatusText));
        OnPropertyChanged(nameof(UdpfsCacheStatusTooltip));
        OnPropertyChanged(nameof(UdpfsUptimeText));
    }

    private void PollUdpfsTelemetry()
    {
        RefreshUdpfsRawMetadata();
        _latestTelemetry = _telemetryTracker.Sample(_latestRawSnapshot);

        OnPropertyChanged(nameof(UdpfsReadRateText));
        OnPropertyChanged(nameof(UdpfsReadPeakText));
        OnPropertyChanged(nameof(UdpfsReadTotalText));
        OnPropertyChanged(nameof(UdpfsReadIopsText));
        OnPropertyChanged(nameof(UdpfsWriteRateText));
        OnPropertyChanged(nameof(UdpfsWritePeakText));
        OnPropertyChanged(nameof(UdpfsWriteTotalText));
        OnPropertyChanged(nameof(UdpfsWriteIopsText));
        OnPropertyChanged(nameof(UdpfsReadHistory));
        OnPropertyChanged(nameof(UdpfsWriteHistory));
        OnPropertyChanged(nameof(UdpfsChartMaxBytesPerSec));
    }

    private void NotifyUdpfsProperties()
    {
        OnPropertyChanged(nameof(IsUdpfsServerRunning));
        OnPropertyChanged(nameof(UdpfsButtonText));
        OnPropertyChanged(nameof(UdpfsStatusBadge));
        OnPropertyChanged(nameof(UdpfsTooltip));
        RefreshUdpfsRawMetadata();
        CommandManager.InvalidateRequerySuggested();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _telemetryTimer?.Stop();
        _udpfsServer.StatusChanged -= OnUdpfsStatusChanged;
        _udpfsServer.Dispose();
    }

    private void SelectFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select USB Drive / OPL Folder"
        };
        if (dlg.ShowDialog() == true)
        {
            bool wasRunning = _udpfsServer.IsRunning;
            UsbPath = dlg.FolderName;
            SaveLastPath(UsbPath);
            LoadGames();
            if (wasRunning)
                StartUdpfsForCurrentFolder(showErrorDialog: true);
        }
    }

    internal void LoadGames()
    {
        Games.Clear();
        SelectedGame = null;

        // Load ul.cfg (split) games
        string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
        var entries = UlCfgService.ReadAll(ulCfgPath);
        var loadedGameIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            entry.Source = GameSource.UlCfg;
            string? coverPath = CoverArtService.FindExistingCover(entry.GameId, UsbPath);
            Games.Add(new GameEntryViewModel(entry, coverPath));
            loadedGameIds.Add(entry.GameId);
        }

        // Load direct ISO games from /DVD and /CD
        ScanIsoFolder("DVD", MediaType.DVD, loadedGameIds);
        ScanIsoFolder("CD", MediaType.CD, loadedGameIds);

        StatusText = $"Loaded {Games.Count} game(s) from {UsbPath}";
    }

    private void ScanIsoFolder(string folderName, MediaType mediaType, HashSet<string> loadedGameIds)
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
                // Non-OPL-named ISO — try to extract game ID from the ISO itself
                string? extractedId = Iso9660Reader.ExtractGameId(filePath);
                if (extractedId == null) continue;

                gameId = extractedId;
                displayName = Path.GetFileNameWithoutExtension(fileName);
            }

            if (loadedGameIds.Contains(gameId)) continue;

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
            loadedGameIds.Add(gameId);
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
        // Extract game ID
        string? gameId = Iso9660Reader.ExtractGameId(isoPath);
        if (gameId == null)
        {
            // Prompt for manual entry
            gameId = PromptForInput("Game ID Not Found",
                "Could not extract Game ID from ISO.\nPlease enter it manually (e.g. SLUS_202.65):");
            if (string.IsNullOrWhiteSpace(gameId)) return Task.CompletedTask;
        }

        string defaultName = Path.GetFileNameWithoutExtension(isoPath);
        if (defaultName.Length > 32) defaultName = defaultName.Substring(0, 32);

        string? displayName = PromptForInput("Game Name",
            $"Enter display name for the game (max 32 characters):", defaultName);
        if (string.IsNullOrWhiteSpace(displayName)) return Task.CompletedTask;
        if (displayName.Length > 32) displayName = displayName.Substring(0, 32);

        // Check for duplicate (both ul.cfg and direct ISO games)
        if (Games.Any(g => g.GameId.Equals(gameId, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"Game {gameId} already exists.", "Duplicate",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }

        // Detect media type
        var mediaType = Iso9660Reader.DetectMediaType(isoPath);

        // Check file size to decide: direct copy vs split
        var fileInfo = new FileInfo(isoPath);
        bool useDirectCopy = fileInfo.Length <= Fat32MaxFileSize;

        // Show progress dialog
        var progressDlg = new ProgressDialog();
        progressDlg.Owner = Application.Current.MainWindow;

        IsBusy = true;
        string? isoFileName = null;
        byte chunkCount = 0;

        if (useDirectCopy)
        {
            progressDlg.SetMessage($"Copying: {displayName}");
            StatusText = $"Copying {Path.GetFileName(isoPath)}...";

            var progress = new Progress<double>(p => progressDlg.UpdateProgress(p));
            var statusProgress = new Progress<string>(s => progressDlg.SetMessage(s));

            var copyTask = Task.Run(async () =>
            {
                isoFileName = await IsoSplitterService.CopyIsoAsync(
                    isoPath, UsbPath, displayName, gameId, mediaType,
                    progress, progressDlg.CancellationToken, statusProgress);
            });

            progressDlg.Loaded += async (_, _) =>
            {
                try
                {
                    await copyTask;
                    progressDlg.CloseDialog();
                }
                catch (OperationCanceledException)
                {
                    // Clean up partial file
                    if (isoFileName != null)
                        IsoSplitterService.DeleteIso(UsbPath, isoFileName, mediaType);
                    progressDlg.CloseDialog();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error copying ISO: {ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    progressDlg.CloseDialog();
                }
            };
        }
        else
        {
            progressDlg.SetMessage($"Splitting: {displayName}");
            StatusText = $"Splitting {Path.GetFileName(isoPath)}...";

            var progress = new Progress<double>(p => progressDlg.UpdateProgress(p));
            var statusProgress = new Progress<string>(s => progressDlg.SetMessage(s));

            var splitTask = Task.Run(async () =>
            {
                chunkCount = await IsoSplitterService.SplitAsync(
                    isoPath, UsbPath, displayName, gameId,
                    progress, progressDlg.CancellationToken, statusProgress);
            });

            progressDlg.Loaded += async (_, _) =>
            {
                try
                {
                    await splitTask;
                    progressDlg.CloseDialog();
                }
                catch (OperationCanceledException)
                {
                    if (chunkCount > 0)
                        IsoSplitterService.DeleteChunks(UsbPath, displayName, gameId, chunkCount);
                    progressDlg.CloseDialog();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error splitting ISO: {ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    progressDlg.CloseDialog();
                }
            };
        }

        bool? result = progressDlg.ShowDialog();
        IsBusy = false;

        if (result != true)
        {
            StatusText = useDirectCopy ? "Copy cancelled." : "Split cancelled.";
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

            string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
            UlCfgService.AppendEntry(ulCfgPath, entry);
        }

        // Add to UI
        string? coverPath = CoverArtService.FindExistingCover(gameId, UsbPath);
        var vm = new GameEntryViewModel(entry, coverPath);
        Games.Add(vm);
        SelectedGame = vm;

        string action = useDirectCopy ? "Copied" : "Split";
        string detail = useDirectCopy ? "ISO" : $"{chunkCount} part(s)";
        StatusText = $"{action}: {displayName} ({gameId}) - {detail}";
        return Task.CompletedTask;
    }

    private void DeleteGame()
    {
        if (SelectedGame == null) return;

        string deleteDetail = SelectedGame.IsDirectIso
            ? "This will delete the ISO file."
            : "This will remove the ul.cfg entry and all chunk files.";

        var result = MessageBox.Show(
            $"Delete \"{SelectedGame.DisplayName}\" ({SelectedGame.GameId})?\n\n{deleteDetail}",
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
                // Delete chunk files
                IsoSplitterService.DeleteChunks(UsbPath, SelectedGame.DisplayName,
                    SelectedGame.GameId, SelectedGame.ChunkCount);

                // Remove from ul.cfg
                string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                UlCfgService.DeleteEntry(ulCfgPath, SelectedGame.GameId);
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

        if (string.IsNullOrWhiteSpace(newName) || newName == SelectedGame.DisplayName)
            return;
        if (newName.Length > 32) newName = newName.Substring(0, 32);

        try
        {
            string oldName = SelectedGame.DisplayName;

            if (SelectedGame.IsDirectIso)
            {
                // Rename the ISO file and keep DVD/games.bin or CD/games.bin cache in sync
                string oldFileName = SelectedGame.IsoFileName!;
                string newFileName = IsoSplitterService.BuildIsoFileName(SelectedGame.GameId, newName);
                IsoSplitterService.RenameIso(UsbPath, oldFileName, newFileName, SelectedGame.Media);
                GamesCacheService.RenameEntry(UsbPath, SelectedGame.Media, SelectedGame.GameId, oldFileName, newName, newFileName);
                SelectedGame.IsoFileName = newFileName;
            }
            else
            {
                // Rename chunk files (CRC changes with name)
                IsoSplitterService.RenameChunks(UsbPath, oldName, newName,
                    SelectedGame.GameId, SelectedGame.ChunkCount);

                // Update ul.cfg
                string ulCfgPath = Path.Combine(UsbPath, "ul.cfg");
                UlCfgService.RenameEntry(ulCfgPath, SelectedGame.GameId, newName);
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
        IsBusy = true;
        StatusText = $"Downloading OPL cover art for {game.GameId}...";

        try
        {
            var statusProgress = new Progress<string>(s => StatusText = s);
            string? path = await CoverArtService.DownloadOplCoverAsync(game.GameId, UsbPath, statusProgress);
            if (path != null)
            {
                game.CoverPath = path;
                StatusText = $"OPL cover art downloaded for {game.GameId} (ART/)";
            }
            else
            {
                StatusText = $"No OPL cover art found for {game.GameId}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Error downloading OPL art: {ex.Message}";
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
        int total = Games.Count;
        int skipped = 0;

        for (int i = 0; i < Games.Count; i++)
        {
            var game = Games[i];
            if (CoverArtService.FindExistingCoverInFolder(game.GameId, UsbPath, CoverArtService.OplArtFolder) != null)
            {
                skipped++;
                continue;
            }

            StatusText = $"Downloading OPL art ({i + 1}/{total}): {game.GameId}...";
            try
            {
                string? path = await CoverArtService.DownloadOplCoverAsync(game.GameId, UsbPath);
                if (path != null)
                {
                    if (string.IsNullOrEmpty(game.CoverPath))
                        game.CoverPath = path;
                    downloaded++;
                }
            }
            catch { /* skip failures */ }
        }

        IsBusy = false;
        StatusText = $"OPL Art: downloaded {downloaded}, {skipped} already in ART/, {total - downloaded - skipped} not found";
    }

    private async void DownloadPs2LauncherArt()
    {
        if (SelectedGame == null) return;

        var game = SelectedGame;
        IsBusy = true;
        StatusText = $"Downloading PS2 Launcher art for {game.GameId}...";

        try
        {
            var statusProgress = new Progress<string>(s => StatusText = s);
            var assets = await CoverArtService.DownloadPs2LauncherAssetsAsync(game.GameId, UsbPath, downloadLogo: true, status: statusProgress);
            if (assets.CoverPath != null)
            {
                game.CoverPath = assets.CoverPath;
                StatusText = assets.LogoPath != null
                    ? $"PS2L cover (ARTL/) and logo (LOGO/) downloaded for {game.GameId}"
                    : $"PS2L cover (ARTL/) downloaded for {game.GameId}";
            }
            else if (assets.LogoPath != null)
            {
                StatusText = $"PS2L logo (LOGO/) downloaded for {game.GameId}; cover not found";
            }
            else
            {
                StatusText = $"No PS2 Launcher art found for {game.GameId}";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Error downloading PS2L art: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void DownloadAllPs2LauncherArt()
    {
        IsBusy = true;
        int coversDownloaded = 0;
        int logosDownloaded = 0;
        int skipped = 0;
        int total = Games.Count;

        for (int i = 0; i < Games.Count; i++)
        {
            var game = Games[i];
            bool hadCover = CoverArtService.FindExistingCoverInFolder(game.GameId, UsbPath, CoverArtService.Ps2LauncherArtFolder) != null;
            bool hadLogo = CoverArtService.FindExistingLogo(game.GameId, UsbPath) != null;
            if (hadCover && hadLogo)
            {
                skipped++;
                continue;
            }

            StatusText = $"Downloading PS2L art ({i + 1}/{total}): {game.GameId}...";
            try
            {
                var assets = await CoverArtService.DownloadPs2LauncherAssetsAsync(game.GameId, UsbPath, downloadLogo: true);
                if (assets.CoverPath != null)
                {
                    game.CoverPath = assets.CoverPath;
                    if (!hadCover)
                        coversDownloaded++;
                }
                if (assets.LogoPath != null && !hadLogo)
                {
                    logosDownloaded++;
                }
            }
            catch { /* skip failures */ }
        }

        IsBusy = false;
        StatusText = $"PS2L Art: {coversDownloaded} cover(s) in ARTL/, {logosDownloaded} logo(s) in LOGO/, {skipped} already complete";
    }

    private void Refresh()
    {
        LoadGames();
    }

    private static System.Windows.Media.Brush FindBrush(string key)
    {
        return (System.Windows.Media.Brush)Application.Current.FindResource(key);
    }

    private static string? PromptForInput(string title, string message, string defaultValue = "")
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
            MaxLength = 32,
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
