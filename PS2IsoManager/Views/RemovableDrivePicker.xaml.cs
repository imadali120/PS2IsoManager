using System.Windows;
using System.Windows.Controls;

namespace PS2IsoManager.Views;

public partial class RemovableDrivePicker : UserControl
{
    internal sealed record Volume(string Name, string FileSystem, string Storage);

    public event EventHandler<string>? OpenRequested;
    public event EventHandler<string>? FormatRequested;
    public event EventHandler? ScanRequested;

    public RemovableDrivePicker() => InitializeComponent();

    internal void SetDrives(IReadOnlyList<Volume> drives)
    {
        Drives.ItemsSource = drives;
        Hint.Text = "No removable drives detected.";
        Hint.Visibility = drives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path }) OpenRequested?.Invoke(this, path);
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => ScanRequested?.Invoke(this, EventArgs.Empty);

    private void Format_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path }) FormatRequested?.Invoke(this, path);
    }
}
