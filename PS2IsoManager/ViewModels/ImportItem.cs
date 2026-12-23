using PS2IsoManager.Models;
using PS2IsoManager.Services;

namespace PS2IsoManager.ViewModels;

/// <summary>One ISO waiting in the import queue.</summary>
public class ImportItem : ViewModelBase
{
    private string _gameId = string.Empty;
    private string _name = string.Empty;
    private bool _useUl;
    private MediaType _media;
    private string? _error;
    private string? _warning;

    public string SourcePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long SizeBytes { get; init; }

    /// <summary>False when the ID came from the disc and is known to be right.</summary>
    public bool IdDetected { get; init; }

    public string SizeText => LibraryVerifier.FormatSize(SizeBytes);

    public string GameId
    {
        get => _gameId;
        set => SetProperty(ref _gameId, value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public bool UseUl
    {
        get => _useUl;
        set
        {
            if (SetProperty(ref _useUl, value))
            {
                OnPropertyChanged(nameof(FormatText));
                OnPropertyChanged(nameof(NameMaxLength));
            }
        }
    }

    public string FormatText => UseUl ? "UL" : "ISO";

    public int NameMaxLength => UseUl ? Iso9660Reader.MaxUlNameLength : Iso9660Reader.MaxIsoNameLength;

    public MediaType Media
    {
        get => _media;
        set
        {
            if (SetProperty(ref _media, value))
                OnPropertyChanged(nameof(MediaText));
        }
    }

    public string MediaText => Media.ToString();

    /// <summary>Blocks the import.</summary>
    public string? Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(Message));
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>Worth knowing, but does not block.</summary>
    public string? Warning
    {
        get => _warning;
        set
        {
            if (SetProperty(ref _warning, value))
                OnPropertyChanged(nameof(Message));
        }
    }

    public string? Message => Error ?? Warning;

    public bool HasError => Error != null;

    public string TrimmedId => GameId.Trim().ToUpperInvariant();

    public string TrimmedName => Name.Trim();

    /// <summary>Bytes of work for the progress display (verified items are read back once).</summary>
    public long Work(bool verify) => SizeBytes * (verify ? 2 : 1);
}
