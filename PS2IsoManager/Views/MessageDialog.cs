using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PS2IsoManager.Views;

/// <summary>
/// The app's own message box: information, warnings, errors and yes/no
/// questions in the current theme. Used the same way as MessageBox.Show.
/// </summary>
public sealed class MessageDialog : Window
{
    private MessageBoxResult _result;

    /// <summary>The text shown in the dialog.</summary>
    public string Message { get; }

    private MessageDialog(string message, string title, MessageBoxButton buttons, MessageBoxImage icon, bool defaultToDecline)
    {
        Message = message;
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        bool question = buttons is MessageBoxButton.YesNo or MessageBoxButton.OKCancel;
        MessageBoxResult accept = buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
        MessageBoxResult decline = buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };
        _result = decline;

        var (glyph, glyphBrush) = icon switch
        {
            MessageBoxImage.Error => ("\uEA39", Brush("HighlightBrush", Brushes.IndianRed)),
            MessageBoxImage.Warning => ("\uE7BA", new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30))),
            MessageBoxImage.Question => ("\uE9CE", Brush("AccentTextBrush", Brushes.SteelBlue)),
            MessageBoxImage.Information => ("\uE946", Brush("AccentTextBrush", Brushes.SteelBlue)),
            _ => (string.Empty, Brushes.Transparent)
        };

        // Header: icon and title, also the handle to drag the dialog by.
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph.Length > 0)
        {
            header.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 18,
                Foreground = glyphBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 10, 0)
            });
        }
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("TextBrush", Brushes.White),
            VerticalAlignment = VerticalAlignment.Center
        });
        var headerBar = new Border
        {
            Background = Brush("PanelBrush", Brushes.Transparent),
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Padding = new Thickness(20, 14, 20, 14),
            Child = header
        };
        headerBar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };

        // Long texts (a list of failed games) scroll instead of growing off screen.
        var text = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = Brush("TextBrush", Brushes.White),
            TextWrapping = TextWrapping.Wrap
        };
        var scroll = new ScrollViewer
        {
            Content = text,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 380,
            Margin = new Thickness(20, 16, 12, 4),
            Padding = new Thickness(0, 0, 8, 0)
        };

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 10, 16, 16)
        };
        Button? declineButton = null;
        if (question)
        {
            declineButton = new Button
            {
                Content = buttons == MessageBoxButton.YesNo ? "No" : "Cancel",
                MinWidth = 84,
                Padding = new Thickness(20, 6, 20, 6),
                Margin = new Thickness(4),
                Background = Brush("SurfaceBrush", Brushes.Gray)
            };
            declineButton.Click += (_, _) => Choose(decline);
            buttonRow.Children.Add(declineButton);
        }
        var acceptButton = new Button
        {
            Content = buttons == MessageBoxButton.YesNo ? "Yes" : "OK",
            MinWidth = 84,
            Padding = new Thickness(20, 6, 20, 6),
            Margin = new Thickness(4)
        };
        acceptButton.Click += (_, _) => Choose(accept);
        buttonRow.Children.Add(acceptButton);

        var layout = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top);
        DockPanel.SetDock(buttonRow, Dock.Bottom);
        layout.Children.Add(headerBar);
        layout.Children.Add(buttonRow);
        layout.Children.Add(scroll);

        Content = new Border
        {
            Background = Brush("BackgroundBrush", Brushes.Black),
            CornerRadius = new CornerRadius(8),
            BorderBrush = Brush("BorderBrush", Brushes.Gray),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8),
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.6, BlurRadius = 16, ShadowDepth = 2 },
            Child = layout
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Choose(declineButton?.IsKeyboardFocused == true ? decline : accept);
            }
            else if (e.Key == Key.Escape) { e.Handled = true; Choose(decline); }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                try { Clipboard.SetText($"{title}\n\n{message}"); } catch { }
            }
        };
        Loaded += (_, _) => (defaultToDecline ? declineButton ?? acceptButton : acceptButton).Focus();
    }

    /// <summary>Closes the dialog with the given answer.</summary>
    public void Choose(MessageBoxResult result)
    {
        _result = result;
        Close();
    }

    public static MessageBoxResult Show(string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None)
    {
        return Show(null, message, title, buttons, icon);
    }

    public static MessageBoxResult Show(Window? owner, string message, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
        bool defaultToDecline = false)
    {
        var dialog = new MessageDialog(message, title, buttons, icon, defaultToDecline);

        // Sit on top of whichever window the user is in.
        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                  ?? Application.Current?.MainWindow;
        if (owner != null && owner != dialog && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
            dialog.Topmost = true;
        }

        dialog.ShowDialog();
        return dialog._result;
    }

    private static Brush Brush(string key, Brush fallback)
    {
        return Application.Current?.TryFindResource(key) as Brush ?? fallback;
    }
}
