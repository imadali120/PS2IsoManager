using System.IO;
using System.Windows.Media.Imaging;
using PS2IsoManager.Models;
using PS2IsoManager.Services;

namespace PS2IsoManager.ViewModels;

/// <summary>Which artwork a game has on the drive.</summary>
public record ArtStatus(string Label, bool Present);

public class GameEntryViewModel : ViewModelBase
{
    private readonly GameEntry _model;
    private string? _coverPath;
    private BitmapImage? _coverImage;
    private IReadOnlyList<ArtStatus> _art = Array.Empty<ArtStatus>();
    private bool _moveSelected;

    public GameEntryViewModel(GameEntry model)
    {
        _model = model;
    }

    public GameEntry Model => _model;

    public bool MoveSelected { get => _moveSelected; set => SetProperty(ref _moveSelected, value); }

    public string DisplayName
    {
        get => _model.DisplayName;
        set
        {
            if (_model.DisplayName != value)
            {
                _model.DisplayName = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CrcHex));
            }
        }
    }

    public string GameId => _model.GameId;

    public string GameIdText => _model.GameId.Length > 0 ? _model.GameId : "No ID";

    public byte ChunkCount
    {
        get => _model.ChunkCount;
        set
        {
            if (_model.ChunkCount != value)
            {
                _model.ChunkCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FormatText));
            }
        }
    }

    public MediaType Media
    {
        get => _model.Media;
        set
        {
            if (_model.Media != value)
            {
                _model.Media = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsDirectIso => _model.Source == GameSource.Iso;

    public string? IsoFileName
    {
        get => _model.IsoFileName;
        set
        {
            if (_model.IsoFileName != value)
            {
                _model.IsoFileName = value;
                OnPropertyChanged();
            }
        }
    }

    public long SizeBytes => _model.SizeBytes;

    public string SizeText => _model.SizeBytes > 0 ? LibraryVerifier.FormatSize(_model.SizeBytes) : "–";

    public string FormatText => IsDirectIso ? "ISO" : $"UL · {ChunkCount} part{(ChunkCount == 1 ? "" : "s")}";

    public string FormatShort => IsDirectIso ? "ISO" : "UL";

    public string CrcHex => OplCrc32.ComputeHex(DisplayName);

    public string? CoverPath => _coverPath;

    public bool HasCover => _coverPath != null;

    public BitmapImage? CoverImage
    {
        get => _coverImage;
        private set => SetProperty(ref _coverImage, value);
    }

    public IReadOnlyList<ArtStatus> Art
    {
        get => _art;
        private set => SetProperty(ref _art, value);
    }

    /// <summary>
    /// Finds and decodes the cover. Safe to call from a background thread:
    /// the image is frozen, and WPF marshals the property change itself.
    /// </summary>
    public void LoadCover(string usbPath)
    {
        string? path = ArtService.FindExistingCover(_model.GameId, usbPath);
        _coverPath = path;
        OnPropertyChanged(nameof(CoverPath));
        OnPropertyChanged(nameof(HasCover));

        if (path == null)
        {
            CoverImage = null;
            return;
        }

        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 420; // enough for the detail panel on a high-DPI screen
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bi.StreamSource = fs;
                bi.EndInit();
            }
            bi.Freeze();
            CoverImage = bi;
        }
        catch
        {
            CoverImage = null;
        }
    }

    /// <summary>Checks which artwork files exist for this game.</summary>
    public void RefreshArt(string usbPath)
    {
        Art = ArtService.AllTypes
            .Select(t => new ArtStatus(ArtService.Label(t), ArtService.FindExisting(_model.GameId, usbPath, t) != null))
            .ToList();
    }
}
