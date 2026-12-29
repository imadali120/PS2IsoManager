using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using PS2IsoManager.Models;
using PS2IsoManager.Services;

namespace PS2IsoManager.Views;

/// <summary>
/// Modal progress for one or more transfers. Workers report from any thread;
/// the dialog redraws on a timer, so a fast drive cannot flood the UI.
/// </summary>
public partial class ProgressDialog : Window
{
    private const double RefreshSeconds = 0.25;
    private const double SpeedSmoothing = 0.25;   // weight of the newest sample
    private const double EtaWarmupSeconds = 3;    // no estimate before this

    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _elapsed = new();
    private readonly object _lock = new();
    private bool _finished;

    // Batch
    private int _itemIndex;
    private int _itemCount = 1;
    private long _batchWork;          // total work units for all items
    private long _finishedWork;       // work units of completed items

    // Current item (guarded by _lock)
    private TransferProgress _latest;
    private long _itemWork;
    private bool _itemVerify;
    private string _itemAction = "Writing";

    // Speed
    private long _lastWorkDone;
    private double _lastSampleSeconds;
    private double _speed;            // bytes per second, smoothed

    public ProgressDialog()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(RefreshSeconds) };
        _timer.Tick += (_, _) => Render();
        Loaded += (_, _) => { _elapsed.Start(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    public CancellationToken CancellationToken => _cts.Token;

    /// <summary>Total bytes of every item in the run; verified items count twice.</summary>
    public void SetBatch(int itemCount, long totalWork, bool showOverall = false)
    {
        _itemCount = Math.Max(1, itemCount);
        _batchWork = Math.Max(1, totalWork);
        OverallPanel.Visibility = showOverall || _itemCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Starts the next item. Must be called on the UI thread.</summary>
    public void BeginItem(int index, string title, long bytes, bool verify, string action = "Writing")
    {
        lock (_lock)
        {
            if (index > 0)
                _finishedWork += _itemWork;
            _itemIndex = index;
            _itemVerify = verify;
            _itemWork = bytes * (verify ? 2 : 1);
            _itemAction = action;
            _latest = new TransferProgress(TransferPhase.Preparing, 0, bytes);
            if (_batchWork <= 1 && _itemCount == 1)
                _batchWork = Math.Max(1, _itemWork);
        }
        MessageText.Text = title;
        CounterText.Text = _itemCount > 1 ? $"GAME {index + 1} OF {_itemCount}" : string.Empty;
        CounterText.Visibility = _itemCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        Render();
    }

    /// <summary>Thread-safe: called by the worker for every buffer it moves.</summary>
    public void Report(TransferProgress progress)
    {
        lock (_lock) _latest = progress;
    }

    public IProgress<TransferProgress> AsProgress() => new DirectProgress(this);

    private sealed class DirectProgress(ProgressDialog owner) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => owner.Report(value);
    }

    private void Render()
    {
        TransferProgress p;
        long itemWork, finishedWork;
        bool verify;
        string action;
        lock (_lock)
        {
            p = _latest;
            itemWork = _itemWork;
            finishedWork = _finishedWork;
            verify = _itemVerify;
            action = _itemAction;
        }

        long itemDone = p.Phase switch
        {
            TransferPhase.Writing => p.BytesDone,
            TransferPhase.Verifying => p.BytesTotal + p.BytesDone,
            TransferPhase.Finishing => itemWork,
            _ => 0
        };
        itemDone = Math.Clamp(itemDone, 0, Math.Max(itemWork, 0));

        double itemFraction = itemWork > 0 ? (double)itemDone / itemWork : 0;
        long workDone = finishedWork + itemDone;
        double overallFraction = Math.Clamp((double)workDone / _batchWork, 0, 1);

        Progress.Value = itemFraction;
        PercentText.Text = $"{(int)(itemFraction * 100)}%";
        OverallProgress.Value = overallFraction;
        OverallText.Text = $"Overall {(int)(overallFraction * 100)}%";

        string parts = p.PartCount > 1 ? $" part {p.Part} of {p.PartCount}" : string.Empty;
        PhaseText.Text = p.Phase switch
        {
            TransferPhase.Preparing => "Preparing...",
            TransferPhase.Allocating => p.PartCount > 1 ? $"Reserving space:{parts}" : "Reserving space...",
            TransferPhase.Writing => $"{action}{parts}",
            TransferPhase.Verifying => $"Verifying{parts}",
            _ => "Finishing..."
        };
        if (_cts.IsCancellationRequested)
            PhaseText.Text = "Cancelling and cleaning up...";

        BytesText.Text = p.BytesTotal > 0 && p.Phase is TransferPhase.Writing or TransferPhase.Verifying
            ? $"{LibraryVerifier.FormatSize(p.BytesDone)} of {LibraryVerifier.FormatSize(p.BytesTotal)}"
            : string.Empty;

        // Speed: exponential moving average over timer ticks.
        double now = _elapsed.Elapsed.TotalSeconds;
        double dt = now - _lastSampleSeconds;
        if (dt >= RefreshSeconds * 0.9)
        {
            double sample = Math.Max(0, workDone - _lastWorkDone) / dt;
            _speed = _speed <= 0 ? sample : _speed + SpeedSmoothing * (sample - _speed);
            _lastWorkDone = workDone;
            _lastSampleSeconds = now;
        }

        bool moving = p.Phase is TransferPhase.Writing or TransferPhase.Verifying;
        SpeedText.Text = moving && _speed > 0 ? $"{_speed / (1024 * 1024):F1} MB/s" : "–";

        long remaining = _batchWork - workDone;
        EtaText.Text = moving && _speed > 1 && now >= EtaWarmupSeconds
            ? FormatDuration(TimeSpan.FromSeconds(remaining / _speed), approximate: true)
            : "–";
        ElapsedText.Text = FormatDuration(_elapsed.Elapsed, approximate: false);
    }

    public static string FormatDuration(TimeSpan t, bool approximate)
    {
        if (!approximate)
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

        if (t.TotalSeconds < 5) return "a few seconds";
        if (t.TotalSeconds < 60) return $"{Math.Ceiling(t.TotalSeconds / 5) * 5:F0} sec";
        if (t.TotalMinutes < 60) return $"{Math.Ceiling(t.TotalMinutes):F0} min";
        return $"{(int)t.TotalHours} h {t.Minutes} min";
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
