using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PS2IsoManager.Services;
using PS2IsoManager.ViewModels;

namespace PS2IsoManager;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        if (DataContext is MainViewModel primary)
        {
            TransferLibrary.ConfigureSecondaryLibrary(primary);
            SecondaryCancel.DataContext = TransferLibrary.SecondaryLibrary;
        }
        TransferLibrary.DrivesChanged += GameList.RemovableDrives.SetDrives;
        GameList.RemovableDrives.OpenRequested += async (_, path) =>
        {
            if (DataContext is MainViewModel { IsBusy: false, IsLoading: false, HasUsbPath: false } library)
                await library.OpenLibraryFolderAsync(path);
        };
        GameList.RemovableDrives.ScanRequested += (_, _) => TransferLibrary.RefreshPanes(this, EventArgs.Empty);
        GameList.RemovableDrives.FormatRequested += (_, path) => TransferLibrary.FormatRemovable(this, path);
        TransferLibrary.MainCheckedActionsChanged += GameList.UpdateCheckedActions;
        GameList.CheckedGamesChanged += (_, _) => TransferLibrary.UpdateCopyButtons();
        GameList.DeleteCheckedRequested += async (_, _) => await TransferLibrary.DeleteChecked(fromMain: true);
        GameList.CopyCheckedRequested += async (_, _) => await TransferLibrary.Transfer(intoMainLibrary: false, move: false);
        GameList.MoveCheckedRequested += async (_, _) => await TransferLibrary.Transfer(intoMainLibrary: false, move: true);
        Closing += (_, e) => e.Cancel |= TransferLibrary.IsBusy || TransferLibrary.SecondaryLibrary?.IsBusy == true;
        GameList.GameSelectionChanged += (_, _) =>
        {
            if (DataContext is MainViewModel { SelectedGame: not null })
            {
                TransferLibrary.ClearSelection();
                ShowMainGameDetails();
            }
        };
        TransferLibrary.GameSelectionChanged += (_, _) =>
        {
            if (TransferLibrary.SelectedGame != null && TransferLibrary.SecondaryLibrary is { } secondary)
            {
                if (DataContext is MainViewModel library) library.SelectedGame = null;
                GameDetails.DataContext = secondary;
            }
            else ShowMainGameDetails();
        };
    }

    private void ShowMainGameDetails()
    {
        GameDetails.DataContext = DataContext;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            ToggleMaximize();
        else
            DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            MaxButton.Content = "\uE922"; // Maximize icon
        }
        else
        {
            WindowState = WindowState.Maximized;
            MaxButton.Content = "\uE923"; // Restore icon
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    public static readonly RoutedCommand FocusSearchCommand = new();

    private void FocusSearch_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        GameList.FocusSearch();
    }

    /// <summary>Opens the drop-down menu attached to a toolbar button.</summary>
    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }

    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string tag)
        {
            if (Enum.TryParse<AppTheme>(tag, out var theme))
                ThemeManager.ApplyTheme(theme);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            bool hasIso = files?.Any(f => f.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) ?? false;
            e.Effects = hasIso ? DragDropEffects.Copy : DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        if (files == null) return;

        if (DataContext is MainViewModel vm)
            _ = vm.AddGamesAsync(files);
    }
}
