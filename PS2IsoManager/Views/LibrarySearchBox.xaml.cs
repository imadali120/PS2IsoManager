using System.Windows;
using System.Windows.Controls;

namespace PS2IsoManager.Views;

public partial class LibrarySearchBox : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(LibrarySearchBox),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (owner, _) => ((LibrarySearchBox)owner).QueryChanged?.Invoke(owner, EventArgs.Empty)));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public event EventHandler? QueryChanged;

    public LibrarySearchBox() => InitializeComponent();

    public void FocusInput()
    {
        Input.Focus();
        Input.SelectAll();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SetCurrentValue(TextProperty, string.Empty);
        Input.Focus();
    }
}
