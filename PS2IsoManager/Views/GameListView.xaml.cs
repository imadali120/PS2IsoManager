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
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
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
