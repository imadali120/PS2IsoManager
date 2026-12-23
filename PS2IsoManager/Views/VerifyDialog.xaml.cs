using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using PS2IsoManager.Services;
using PS2IsoManager.ViewModels;

namespace PS2IsoManager.Views;

/// <summary>One finding in the list, with its repair tick box.</summary>
public class IssueRow : ViewModelBase
{
    private bool _isSelected;
    private string? _result;

    public IssueRow(LibraryIssue issue)
    {
        Issue = issue;
        // Repairs that delete game data are never ticked for the user.
        _isSelected = issue.CanRepair && !issue.RepairDeletesData;
    }

    public LibraryIssue Issue { get; }

    public bool CanRepair => Issue.CanRepair && _result == null;

    public bool IsError => Issue.Severity == IssueSeverity.Error;

    public string SeverityText => Issue.Severity switch
    {
        IssueSeverity.Error => "PROBLEM",
        IssueSeverity.Warning => "WARNING",
        _ => "NOTE"
    };

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string? Result
    {
        get => _result;
        set
        {
            if (SetProperty(ref _result, value))
            {
                OnPropertyChanged(nameof(HasResult));
                OnPropertyChanged(nameof(CanRepair));
            }
        }
    }

    public bool HasResult => _result != null;
}

/// <summary>
/// Checks that ul.cfg and the files on the drive agree, lists what is wrong,
/// and repairs only what the user ticks.
/// </summary>
public partial class VerifyDialog : Window
{
    private readonly string _usbPath;
    private readonly ObservableCollection<IssueRow> _rows = new();
    private bool _busy;
    private bool _repairing;

    public VerifyDialog(string usbPath)
    {
        InitializeComponent();
        _usbPath = usbPath;
        IssueList.ItemsSource = _rows;
        Loaded += async (_, _) => await ScanAsync();
    }

    /// <summary>True when a repair changed something, so the library should be reloaded.</summary>
    public bool MadeChanges { get; private set; }

    private async Task ScanAsync()
    {
        if (_busy) return;
        _busy = true;
        RescanButton.IsEnabled = false;
        RepairButton.IsEnabled = false;
        CleanPanel.Visibility = Visibility.Collapsed;
        SummaryText.Text = "Checking the drive...";

        foreach (var row in _rows) row.PropertyChanged -= Row_PropertyChanged;
        _rows.Clear();

        try
        {
            // Titles are used to name games that are on the drive but not listed.
            try { await GameTitleDatabase.EnsureLoadedAsync(); } catch { }

            var issues = await Task.Run(() => LibraryVerifier.Scan(_usbPath));
            foreach (var issue in issues.OrderByDescending(i => i.Severity))
            {
                var row = new IssueRow(issue);
                row.PropertyChanged += Row_PropertyChanged;
                _rows.Add(row);
            }

            int problems = issues.Count(i => i.Severity == IssueSeverity.Error);
            int others = issues.Count - problems;
            SummaryText.Text = issues.Count == 0
                ? _usbPath
                : $"{problems} problem(s), {others} other finding(s) in {_usbPath}";
            CleanPanel.Visibility = issues.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            SummaryText.Text = $"The drive could not be checked: {ex.Message}";
        }
        finally
        {
            _busy = false;
            RescanButton.IsEnabled = true;
            UpdateRepairButton();
        }
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IssueRow.IsSelected))
            UpdateRepairButton();
    }

    private void UpdateRepairButton()
    {
        int selected = _rows.Count(r => r.CanRepair && r.IsSelected);
        RepairButton.IsEnabled = !_busy && selected > 0;
        RepairButton.Content = selected > 0 ? $"Repair Selected ({selected})" : "Repair Selected";
    }

    private async void RepairButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = _rows.Where(r => r.CanRepair && r.IsSelected).ToList();
        if (selected.Count == 0) return;

        var deleting = selected.Where(r => r.Issue.RepairDeletesData).ToList();
        if (deleting.Count > 0)
        {
            string list = string.Join("\n", deleting.Select(r => "• " + r.Issue.RepairText));
            if (MessageDialog.Show(this,
                    $"{deleting.Count} of the selected repairs delete files from the drive. This cannot be undone.\n\n{list}\n\nContinue?",
                    "Verify Library", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        _busy = true;
        _repairing = true;
        RepairButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        CloseButton.IsEnabled = false;

        int repaired = 0;
        // ul.cfg.bak keeps the file as it was before the first of these repairs.
        using (UlCfgService.BeginBackupScope())
        {
            foreach (var row in selected)
            {
                try
                {
                    await Task.Run(row.Issue.Repair!);
                    row.Result = "Repaired.";
                    repaired++;
                    MadeChanges = true;
                }
                catch (Exception ex)
                {
                    row.Result = $"Could not repair: {ex.Message}";
                }
            }
        }

        _busy = false;
        _repairing = false;
        CloseButton.IsEnabled = true;
        RescanButton.IsEnabled = true;
        FooterText.Text = $"{repaired} of {selected.Count} repair(s) done. Scan again to confirm.";
        UpdateRepairButton();
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        FooterText.Text = "Nothing is changed until you choose Repair.";
        await ScanAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The drive is being changed: stay open until the repairs are done.
        if (_repairing) e.Cancel = true;
        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DragMove();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_busy)
        {
            Close();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
