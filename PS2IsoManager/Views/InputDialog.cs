using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace PS2IsoManager.Views;

/// <summary>Small themed "type a value" prompt.</summary>
public static class InputDialog
{
    private static Brush FindBrush(string key) => (Brush)Application.Current.FindResource(key);

    /// <summary>Returns the entered text, or null if the prompt was cancelled.</summary>
    public static string? Show(string title, string message, string defaultValue = "", int maxLength = 32)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };

        var border = new Border
        {
            Background = FindBrush("BackgroundBrush"),
            CornerRadius = new CornerRadius(8),
            BorderBrush = FindBrush("BorderBrush"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8),
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.6, BlurRadius = 16, ShadowDepth = 2 }
        };

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = FindBrush("TextBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        });

        panel.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = FindBrush("TextDimBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var textBox = new TextBox { Text = defaultValue, MaxLength = maxLength };
        panel.Children.Add(textBox);

        var counter = new TextBlock
        {
            FontSize = 11,
            Foreground = FindBrush("TextVeryDimBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 12)
        };
        void UpdateCounter() => counter.Text = $"{textBox.Text.Length} / {maxLength}";
        textBox.TextChanged += (_, _) => UpdateCounter();
        UpdateCounter();
        panel.Children.Add(counter);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(20, 6, 20, 6), Margin = new Thickness(4), Background = FindBrush("SurfaceBrush") };
        var okBtn = new Button { Content = "OK", Padding = new Thickness(20, 6, 20, 6), Margin = new Thickness(4) };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);
        panel.Children.Add(buttons);

        string? result = null;
        okBtn.Click += (_, _) => { result = textBox.Text; dlg.Close(); };
        cancelBtn.Click += (_, _) => dlg.Close();
        dlg.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { result = textBox.Text; dlg.Close(); }
            else if (e.Key == Key.Escape) { result = null; dlg.Close(); }
        };

        border.Child = panel;
        dlg.Content = border;
        dlg.Loaded += (_, _) => { textBox.Focus(); textBox.SelectAll(); };
        dlg.ShowDialog();
        return result;
    }
}
