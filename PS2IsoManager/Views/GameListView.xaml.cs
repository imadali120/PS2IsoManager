using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PS2IsoManager.ViewModels;

namespace PS2IsoManager.Views;

public partial class GameListView : UserControl
{
    public GameListView()
    {
        InitializeComponent();
        GamesList.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
            new RoutedEventHandler((_, _) => CheckedGamesChanged?.Invoke(this, EventArgs.Empty)));
        GamesList.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource == GamesList) GameSelectionChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    public event EventHandler? GameSelectionChanged;
    internal RemovableDrivePicker RemovableDrives => DrivePicker;
    public event EventHandler? CheckedGamesChanged;
    public event EventHandler? DeleteCheckedRequested;
    public event EventHandler? CopyCheckedRequested;
    public event EventHandler? MoveCheckedRequested;

    internal void UpdateCheckedActions(bool hasCheckedGames, bool canTransfer, bool busy)
    {
        CheckedActions.IsEnabled = hasCheckedGames && !busy;
        CopyCheckedButton.IsEnabled = MoveCheckedButton.IsEnabled = canTransfer;
    }

    private void DeleteChecked_Click(object sender, RoutedEventArgs e) => DeleteCheckedRequested?.Invoke(this, EventArgs.Empty);
    private void CopyChecked_Click(object sender, RoutedEventArgs e) => CopyCheckedRequested?.Invoke(this, EventArgs.Empty);
    private void MoveChecked_Click(object sender, RoutedEventArgs e) => MoveCheckedRequested?.Invoke(this, EventArgs.Empty);

    public void FocusSearch()
    {
        SearchBox.FocusInput();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (DataContext is MainViewModel vm) vm.SearchText = string.Empty;
            GamesList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && GamesList.Items.Count > 0)
        {
            // Arrow down from the search box moves into the results.
            if (GamesList.SelectedIndex < 0) GamesList.SelectedIndex = 0;
            (GamesList.ItemContainerGenerator.ContainerFromIndex(GamesList.SelectedIndex) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    private void SortButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }
}
