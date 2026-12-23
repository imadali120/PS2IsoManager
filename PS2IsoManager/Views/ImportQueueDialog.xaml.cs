using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using PS2IsoManager.Models;
using PS2IsoManager.Services;
using PS2IsoManager.ViewModels;

namespace PS2IsoManager.Views;

/// <summary>
/// One editable list of everything about to be added: ID, name, format and
/// media per game, checked as you type, with the space needed against the
/// space free. Replaces a prompt per game.
/// </summary>
public partial class ImportQueueDialog : Window
{
    private const long SpaceMargin = 4 * 1024 * 1024;

    private readonly ImportContext _context;
    private bool _validating;

    public ImportQueueDialog(IEnumerable<ImportItem> items, ImportContext context)
    {
        InitializeComponent();
        _context = context;

        Items = new ObservableCollection<ImportItem>(items);
        foreach (var item in Items)
            item.PropertyChanged += Item_PropertyChanged;

        ItemsList.ItemsSource = Items;
        VerifyCheck.IsChecked = context.Verify;
        Validate();
    }

    public ObservableCollection<ImportItem> Items { get; }

    public bool Verify => VerifyCheck.IsChecked == true;

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImportItem.GameId) or nameof(ImportItem.Name)
            or nameof(ImportItem.UseUl) or nameof(ImportItem.Media))
            Validate();
    }

    /// <summary>Checks every row against OPL's rules, the drive and the other rows.</summary>
    private void Validate()
    {
        if (_validating) return;
        _validating = true;
        try
        {
            var ulKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var isoKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var game in _context.Existing)
            {
                if (game.IsDirectIso)
                    isoKeys.Add($"{game.Media}|{game.IsoFileName}");
                else
                    ulKeys.Add($"{game.CrcHex}|{game.GameId}");
            }
            var existingIds = _context.Existing.Where(g => g.GameId.Length > 0)
                .ToLookup(g => g.GameId, StringComparer.OrdinalIgnoreCase);

            foreach (var item in Items)
            {
                string id = item.TrimmedId;
                string name = item.TrimmedName;
                string? error = null;
                string? warning = null;

                if (name.Length == 0)
                {
                    error = "Enter a name.";
                }
                else if (item.UseUl)
                {
                    if (!Iso9660Reader.IsUsableGameId(id))
                        error = id.Length == 0
                            ? "UL format needs a Game ID (the boot file name, e.g. SLUS_202.65)."
                            : "Not a usable Game ID: up to 12 letters, digits, '_' or '.', no spaces.";
                    else if (name.Length > Iso9660Reader.MaxUlNameLength)
                        error = $"UL names can be {Iso9660Reader.MaxUlNameLength} characters at most ({name.Length} now).";
                    else if (!ulKeys.Add($"{OplCrc32.ComputeHex(name)}|{id}"))
                        error = "A UL game with this name and ID already exists. Change the name.";
                }
                else
                {
                    string fileName = IsoSplitterService.BuildIsoFileName(id, name);
                    if (item.SizeBytes > _context.MaxFileSize)
                        error = "Larger than 4 GiB: does not fit as one file on this drive. Switch to UL.";
                    else if (id.Length > 0 && !Iso9660Reader.IsUsableGameId(id))
                        error = "Not a usable Game ID: up to 12 letters, digits, '_' or '.', no spaces.";
                    else if (id.Length > Iso9660Reader.MaxIsoGameIdLength)
                        error = "OPL cuts a 12-character boot file name short when the game is an ISO. Switch to UL.";
                    else if (!isoKeys.Add($"{item.Media}|{fileName}"))
                        error = $"\"{fileName}\" already exists in the {item.Media} folder. Change the name.";
                    else if (id.Length == 0)
                        warning = "No Game ID could be read. OPL may not list this ISO.";
                }

                if (error == null && warning == null && id.Length > 0 && existingIds.Contains(id))
                    warning = $"Same ID as \"{existingIds[id].First().DisplayName}\", already on the drive.";

                item.Error = error;
                item.Warning = warning;
            }

            long total = Items.Sum(i => i.SizeBytes);
            long needed = total + (Items.Count > 0 ? SpaceMargin : 0);
            bool fits = _context.FreeSpace == null || _context.FreeSpace >= needed;
            int errors = Items.Count(i => i.HasError);

            TotalsText.Text = $"{Items.Count} game(s) · {LibraryVerifier.FormatSize(total)}";
            TotalsText.Foreground = (System.Windows.Media.Brush)FindResource(fits ? "TextBrush" : "HighlightBrush");

            string drive = _context.FreeSpace != null ? $"{LibraryVerifier.FormatSize(_context.FreeSpace.Value)} free" : "Free space unknown";
            if (!string.IsNullOrEmpty(_context.FileSystem)) drive += $" · {_context.FileSystem}";
            if (!fits)
                drive = $"Not enough space: {drive}. Remove some games from the list.";
            else if (string.Equals(_context.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase))
                drive += " · exFAT needs OPL 1.2.0 beta or newer";
            else if (errors > 0)
                drive = $"{errors} game(s) need attention before adding. {drive}";
            DriveText.Text = drive;

            StartButton.Content = Items.Count == 1 ? "Add 1 game" : $"Add {Items.Count} games";
            StartButton.IsEnabled = Items.Count > 0 && errors == 0 && fits;
        }
        finally
        {
            _validating = false;
        }
    }

    private void FormatButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ImportItem item)
            item.UseUl = !item.UseUl;
    }

    private void MediaButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ImportItem item)
            item.Media = item.Media == MediaType.CD ? MediaType.DVD : MediaType.CD;
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ImportItem item)
        {
            item.PropertyChanged -= Item_PropertyChanged;
            Items.Remove(item);
            Validate();
        }
    }

    private void VerifyCheck_Changed(object sender, RoutedEventArgs e)
    {
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        Validate();
        if (!StartButton.IsEnabled) return;

        // The sources may have moved while the list was open.
        var missing = Items.Where(i => !File.Exists(i.SourcePath)).ToList();
        if (missing.Count > 0)
        {
            MessageDialog.Show(this, "These files are no longer there:\n\n" + string.Join("\n", missing.Select(i => i.SourcePath)),
                "Add Games", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DragMove();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
