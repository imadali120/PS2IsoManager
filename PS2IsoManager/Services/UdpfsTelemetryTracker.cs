using System.Diagnostics;
using System.Globalization;

namespace PS2IsoManager.Services;

/// <summary>
/// Lock-free point-in-time raw telemetry counters captured from <see cref="UdpfsServerService"/>.
/// </summary>
public readonly record struct UdpfsRawTelemetrySnapshot(
    bool IsRunning,
    string PrimaryLanIp,
    int Port,
    string? ConnectedClientIp,
    int ActiveHandleCount,
    string ActiveFilePath,
    long BytesRead,
    long BytesWritten,
    long ReadOps,
    long WriteOps,
    DateTime? StartedAtUtc,
    DateTime? LastActivityUtc,
    long Retransmits = 0,
    long NacksReceived = 0,
    long Timeouts = 0,
    int PacingMicroseconds = 0,
    long CacheHits = 0,
    long CacheMisses = 0,
    long MaxDiskReadMicroseconds = 0);

/// <summary>
/// Computed telemetry sample ready for UI rendering (rates, peaks, totals, IOPS, and rolling graph series).
/// </summary>
public sealed record UdpfsTelemetrySample(
    double ReadBytesPerSec,
    double WriteBytesPerSec,
    double PeakReadBytesPerSec,
    double PeakWriteBytesPerSec,
    double ReadOpsPerSec,
    double WriteOpsPerSec,
    long SessionBytesRead,
    long SessionBytesWritten,
    double ChartMaxBytesPerSec,
    double[] ReadHistory,
    double[] WriteHistory);

/// <summary>
/// Deterministic, rolling-window throughput & IOPS calculator for the integrated UDPFS server.
/// Tracks a 120-sample history (30 seconds at 250 ms polling) for live Read (PS2 &lt;- PC) and Write (PS2 -&gt; PC) curves.
/// </summary>
public sealed class UdpfsTelemetryTracker
{
    public const int HistoryCapacity = 120;

    private static readonly double[] ScaleSteps =
    {
        64.0 * 1024.0,          // 64 KB/s
        256.0 * 1024.0,         // 256 KB/s
        512.0 * 1024.0,         // 512 KB/s
        1.0 * 1024.0 * 1024.0,  // 1 MB/s
        2.0 * 1024.0 * 1024.0,  // 2 MB/s
        4.0 * 1024.0 * 1024.0,  // 4 MB/s
        8.0 * 1024.0 * 1024.0,  // 8 MB/s
        12.0 * 1024.0 * 1024.0, // 12 MB/s (near PS2 100Mbps Fast Ethernet practical ceiling)
        16.0 * 1024.0 * 1024.0, // 16 MB/s
        32.0 * 1024.0 * 1024.0  // 32 MB/s
    };

    private readonly double _tickFrequency;
    private readonly double[] _readRing = new double[HistoryCapacity];
    private readonly double[] _writeRing = new double[HistoryCapacity];
    private int _ringHead;

    private bool _hasBaseline;
    private long _lastTimestamp;
    private long _lastBytesRead;
    private long _lastBytesWritten;
    private long _lastReadOps;
    private long _lastWriteOps;

    private long _baselineBytesRead;
    private long _baselineBytesWritten;
    private long _baselineRetransmits;
    private long _baselineNacks;
    private long _baselineTimeouts;
    private long _baselineCacheHits;
    private long _baselineCacheMisses;

    private double _smoothedReadBps;
    private double _smoothedWriteBps;
    private double _peakReadBps;
    private double _peakWriteBps;

    public UdpfsTelemetryTracker(double? tickFrequency = null)
    {
        _tickFrequency = tickFrequency ?? Stopwatch.Frequency;
        if (_tickFrequency <= 0)
            _tickFrequency = 1.0;
    }

    public void Reset(
        long currentBytesRead = 0,
        long currentBytesWritten = 0,
        long currentReadOps = 0,
        long currentWriteOps = 0,
        long? timestampTicks = null,
        long currentRetransmits = 0,
        long currentNacks = 0,
        long currentTimeouts = 0,
        long currentCacheHits = 0,
        long currentCacheMisses = 0)
    {
        Array.Clear(_readRing);
        Array.Clear(_writeRing);
        _ringHead = 0;

        _baselineBytesRead = currentBytesRead;
        _baselineBytesWritten = currentBytesWritten;
        _baselineRetransmits = currentRetransmits;
        _baselineNacks = currentNacks;
        _baselineTimeouts = currentTimeouts;
        _baselineCacheHits = currentCacheHits;
        _baselineCacheMisses = currentCacheMisses;

        _lastBytesRead = currentBytesRead;
        _lastBytesWritten = currentBytesWritten;
        _lastReadOps = currentReadOps;
        _lastWriteOps = currentWriteOps;
        _lastTimestamp = timestampTicks ?? Stopwatch.GetTimestamp();
        _hasBaseline = true;

        _smoothedReadBps = 0;
        _smoothedWriteBps = 0;
        _peakReadBps = 0;
        _peakWriteBps = 0;
    }

    public UdpfsTelemetrySample Sample(in UdpfsRawTelemetrySnapshot raw, long? timestampTicks = null)
    {
        long now = timestampTicks ?? Stopwatch.GetTimestamp();

        if (!raw.IsRunning)
        {
            _smoothedReadBps = 0;
            _smoothedWriteBps = 0;
            _hasBaseline = false;
            return BuildSample(0, 0, 0, 0, 0, 0);
        }

        // Handle server restart where counters dropped back to zero
        if (!_hasBaseline || raw.BytesRead < _lastBytesRead || raw.BytesWritten < _lastBytesWritten)
        {
            _baselineBytesRead = 0;
            _baselineBytesWritten = 0;
            _baselineRetransmits = 0;
            _baselineNacks = 0;
            _baselineTimeouts = 0;
            _baselineCacheHits = 0;
            _baselineCacheMisses = 0;
            _lastBytesRead = raw.BytesRead;
            _lastBytesWritten = raw.BytesWritten;
            _lastReadOps = raw.ReadOps;
            _lastWriteOps = raw.WriteOps;
            _lastTimestamp = now;
            _hasBaseline = true;
            _smoothedReadBps = 0;
            _smoothedWriteBps = 0;
            return BuildSample(0, 0, 0, 0, raw.BytesRead, raw.BytesWritten);
        }

        double dtSec = (now - _lastTimestamp) / _tickFrequency;
        if (dtSec <= 0.001)
            dtSec = 0.001;

        long deltaRead = Math.Max(0, raw.BytesRead - _lastBytesRead);
        long deltaWrite = Math.Max(0, raw.BytesWritten - _lastBytesWritten);
        long deltaReadOps = Math.Max(0, raw.ReadOps - _lastReadOps);
        long deltaWriteOps = Math.Max(0, raw.WriteOps - _lastWriteOps);

        double instantReadBps = deltaRead / dtSec;
        double instantWriteBps = deltaWrite / dtSec;
        double readIops = deltaReadOps / dtSec;
        double writeIops = deltaWriteOps / dtSec;

        // Responsive smoothing when active; snap cleanly to 0 on idle intervals
        _smoothedReadBps = deltaRead == 0
            ? (_smoothedReadBps < 1024.0 ? 0.0 : _smoothedReadBps * 0.25)
            : (_smoothedReadBps <= 0.0 ? instantReadBps : instantReadBps * 0.70 + _smoothedReadBps * 0.30);

        _smoothedWriteBps = deltaWrite == 0
            ? (_smoothedWriteBps < 1024.0 ? 0.0 : _smoothedWriteBps * 0.25)
            : (_smoothedWriteBps <= 0.0 ? instantWriteBps : instantWriteBps * 0.70 + _smoothedWriteBps * 0.30);

        if (instantReadBps > _peakReadBps)
            _peakReadBps = instantReadBps;
        if (instantWriteBps > _peakWriteBps)
            _peakWriteBps = instantWriteBps;

        _readRing[_ringHead] = _smoothedReadBps;
        _writeRing[_ringHead] = _smoothedWriteBps;
        _ringHead = (_ringHead + 1) % HistoryCapacity;

        _lastTimestamp = now;
        _lastBytesRead = raw.BytesRead;
        _lastBytesWritten = raw.BytesWritten;
        _lastReadOps = raw.ReadOps;
        _lastWriteOps = raw.WriteOps;

        long sessionRead = Math.Max(0, raw.BytesRead - _baselineBytesRead);
        long sessionWrite = Math.Max(0, raw.BytesWritten - _baselineBytesWritten);

        return BuildSample(_smoothedReadBps, _smoothedWriteBps, readIops, writeIops, sessionRead, sessionWrite);
    }

    private UdpfsTelemetrySample BuildSample(
        double readBps,
        double writeBps,
        double readIops,
        double writeIops,
        long sessionRead,
        long sessionWrite)
    {
        var readCopy = new double[HistoryCapacity];
        var writeCopy = new double[HistoryCapacity];
        double windowMax = 0.0;

        for (int i = 0; i < HistoryCapacity; i++)
        {
            int src = (_ringHead + i) % HistoryCapacity;
            double r = _readRing[src];
            double w = _writeRing[src];
            readCopy[i] = r;
            writeCopy[i] = w;
            if (r > windowMax) windowMax = r;
            if (w > windowMax) windowMax = w;
        }

        double ceiling = SelectChartCeiling(windowMax);

        return new UdpfsTelemetrySample(
            ReadBytesPerSec: readBps,
            WriteBytesPerSec: writeBps,
            PeakReadBytesPerSec: _peakReadBps,
            PeakWriteBytesPerSec: _peakWriteBps,
            ReadOpsPerSec: readIops,
            WriteOpsPerSec: writeIops,
            SessionBytesRead: sessionRead,
            SessionBytesWritten: sessionWrite,
            ChartMaxBytesPerSec: ceiling,
            ReadHistory: readCopy,
            WriteHistory: writeCopy);
    }

    public long GetSessionRetransmits(in UdpfsRawTelemetrySnapshot raw) => Math.Max(0, raw.Retransmits - _baselineRetransmits);
    public long GetSessionNacks(in UdpfsRawTelemetrySnapshot raw) => Math.Max(0, raw.NacksReceived - _baselineNacks);
    public long GetSessionTimeouts(in UdpfsRawTelemetrySnapshot raw) => Math.Max(0, raw.Timeouts - _baselineTimeouts);
    public long GetSessionCacheHits(in UdpfsRawTelemetrySnapshot raw) => Math.Max(0, raw.CacheHits - _baselineCacheHits);
    public long GetSessionCacheMisses(in UdpfsRawTelemetrySnapshot raw) => Math.Max(0, raw.CacheMisses - _baselineCacheMisses);

    public double? GetSessionCacheHitPercent(in UdpfsRawTelemetrySnapshot raw)
    {
        long hits = GetSessionCacheHits(raw);
        long misses = GetSessionCacheMisses(raw);
        long total = hits + misses;
        if (total <= 0)
            return null;
        return (hits * 100.0) / total;
    }

    public static double SelectChartCeiling(double maxObservedBytesPerSec)
    {
        if (maxObservedBytesPerSec <= 0.0)
            return ScaleSteps[0];

        double target = maxObservedBytesPerSec * 1.15;
        foreach (double step in ScaleSteps)
        {
            if (target <= step)
                return step;
        }

        double mb = Math.Ceiling(target / (1024.0 * 1024.0));
        return mb * 1024.0 * 1024.0;
    }

    public static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec < 1.0)
            return "0 KB/s";

        if (bytesPerSec < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec:F0} B/s");

        double kb = bytesPerSec / 1024.0;
        if (kb < 100.0)
            return string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB/s");
        if (kb < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{kb:F0} KB/s");

        double mb = bytesPerSec / (1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F2} MB/s");
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        if (bytes < 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");

        double kb = bytes / 1024.0;
        if (kb < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB");

        double mb = kb / 1024.0;
        if (mb < 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{mb:F2} MB");

        double gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:F2} GB");
    }
}
