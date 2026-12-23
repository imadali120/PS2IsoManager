using System.Windows;

namespace PS2IsoManager.Views;

public partial class ProgressDialog : Window
{
    private readonly CancellationTokenSource _cts = new();
    private bool _finished;

    public ProgressDialog()
    {
        InitializeComponent();
    }

    public CancellationToken CancellationToken => _cts.Token;

    public void UpdateProgress(double fraction)
    {
        Dispatcher.Invoke(() =>
        {
            int pct = (int)(fraction * 100);
            Progress.Value = pct;
            PercentText.Text = $"{pct}%";
        });
    }

    public void SetMessage(string message)
    {
        Dispatcher.Invoke(() => MessageText.Text = message);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        RequestCancel();
    }

    private void RequestCancel()
    {
        _cts.Cancel();
        CancelButton.IsEnabled = false;
        CancelButton.Content = "Cancelling...";
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Alt+F4 while work is still running: cancel the work and stay open
        // until it has actually stopped, otherwise it keeps writing unseen.
        if (!_finished)
        {
            e.Cancel = true;
            if (!_cts.IsCancellationRequested)
                RequestCancel();
        }
        base.OnClosing(e);
    }

    public void CloseDialog()
    {
        Dispatcher.Invoke(() =>
        {
            _finished = true;
            Close();
        });
    }
}
