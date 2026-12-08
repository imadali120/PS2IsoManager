using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PS2IsoManager.Services;

namespace PS2IsoManager.Views;

/// <summary>
/// High-DPI, hardware-accelerated dual-trace real-time throughput chart for UDPFS Read (PS2 &lt;- PC) and Write (PS2 -&gt; PC).
/// </summary>
public sealed class UdpfsThroughputChart : FrameworkElement
{
    public static readonly DependencyProperty ReadSamplesProperty = DependencyProperty.Register(
        nameof(ReadSamples),
        typeof(IReadOnlyList<double>),
        typeof(UdpfsThroughputChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WriteSamplesProperty = DependencyProperty.Register(
        nameof(WriteSamples),
        typeof(IReadOnlyList<double>),
        typeof(UdpfsThroughputChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxBytesPerSecProperty = DependencyProperty.Register(
        nameof(MaxBytesPerSec),
        typeof(double),
        typeof(UdpfsThroughputChart),
        new FrameworkPropertyMetadata(64.0 * 1024.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridLineBrushProperty = DependencyProperty.Register(
        nameof(GridLineBrush),
        typeof(Brush),
        typeof(UdpfsThroughputChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(40, 148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisLabelBrushProperty = DependencyProperty.Register(
        nameof(AxisLabelBrush),
        typeof(Brush),
        typeof(UdpfsThroughputChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(148, 163, 184)), FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Color ReadColor = Color.FromRgb(0x10, 0xB9, 0x81);  // Emerald 500
    private static readonly Color WriteColor = Color.FromRgb(0xF5, 0x9E, 0x0B); // Amber 500

    private static readonly Pen ReadPen;
    private static readonly Pen WritePen;
    private static readonly Brush ReadFill;
    private static readonly Brush WriteFill;
    private static readonly Brush ReadDotBrush;
    private static readonly Brush WriteDotBrush;
    private static readonly Typeface AxisTypeface = new("Consolas");

    static UdpfsThroughputChart()
    {
        ReadPen = new Pen(new SolidColorBrush(ReadColor), 1.75) { LineJoin = PenLineJoin.Round };
        ReadPen.Freeze();

        WritePen = new Pen(new SolidColorBrush(WriteColor), 1.75) { LineJoin = PenLineJoin.Round };
        WritePen.Freeze();

        var readGrad = new LinearGradientBrush(
            Color.FromArgb(72, ReadColor.R, ReadColor.G, ReadColor.B),
            Color.FromArgb(6, ReadColor.R, ReadColor.G, ReadColor.B),
            new Point(0, 0), new Point(0, 1));
        readGrad.Freeze();
        ReadFill = readGrad;

        var writeGrad = new LinearGradientBrush(
            Color.FromArgb(72, WriteColor.R, WriteColor.G, WriteColor.B),
            Color.FromArgb(6, WriteColor.R, WriteColor.G, WriteColor.B),
            new Point(0, 0), new Point(0, 1));
        writeGrad.Freeze();
        WriteFill = writeGrad;

        var rDot = new SolidColorBrush(ReadColor);
        rDot.Freeze();
        ReadDotBrush = rDot;

        var wDot = new SolidColorBrush(WriteColor);
        wDot.Freeze();
        WriteDotBrush = wDot;
    }

    public UdpfsThroughputChart()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
    }

    public IReadOnlyList<double>? ReadSamples
    {
        get => (IReadOnlyList<double>?)GetValue(ReadSamplesProperty);
        set => SetValue(ReadSamplesProperty, value);
    }

    public IReadOnlyList<double>? WriteSamples
    {
        get => (IReadOnlyList<double>?)GetValue(WriteSamplesProperty);
        set => SetValue(WriteSamplesProperty, value);
    }

    public double MaxBytesPerSec
    {
        get => (double)GetValue(MaxBytesPerSecProperty);
        set => SetValue(MaxBytesPerSecProperty, value);
    }

    public Brush GridLineBrush
    {
        get => (Brush)GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    public Brush AxisLabelBrush
    {
        get => (Brush)GetValue(AxisLabelBrushProperty);
        set => SetValue(AxisLabelBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 24)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double padTop = 6;
        double padBottom = 14;
        double padLeft = 4;
        double padRight = 58;

        double plotW = Math.Max(10, w - padLeft - padRight);
        double plotH = Math.Max(10, h - padTop - padBottom);
        double maxVal = Math.Max(1024.0, MaxBytesPerSec);

        // Horizontal dashed gridlines (100%, 50%, 0%) + vertical 10s guides
        var gridPen = new Pen(GridLineBrush, 1.0)
        {
            DashStyle = new DashStyle(new[] { 3.0, 4.0 }, 0)
        };
        gridPen.Freeze();

        var baseLinePen = new Pen(GridLineBrush, 1.0);
        baseLinePen.Freeze();

        double yTop = Math.Floor(padTop) + 0.5;
        double yMid = Math.Floor(padTop + plotH * 0.5) + 0.5;
        double yBot = Math.Floor(padTop + plotH) + 0.5;

        dc.DrawLine(gridPen, new Point(padLeft, yTop), new Point(padLeft + plotW, yTop));
        dc.DrawLine(gridPen, new Point(padLeft, yMid), new Point(padLeft + plotW, yMid));
        dc.DrawLine(baseLinePen, new Point(padLeft, yBot), new Point(padLeft + plotW, yBot));

        for (int i = 1; i <= 2; i++)
        {
            double vx = Math.Floor(padLeft + plotW * (i / 3.0)) + 0.5;
            dc.DrawLine(gridPen, new Point(vx, yTop), new Point(vx, yBot));
        }

        // Right-hand Y-axis scale labels
        DrawLabel(dc, UdpfsTelemetryTracker.FormatRate(maxVal), padLeft + plotW + 6, yTop - 5, dpi);
        DrawLabel(dc, UdpfsTelemetryTracker.FormatRate(maxVal * 0.5), padLeft + plotW + 6, yMid - 5, dpi);
        DrawLabel(dc, "0", padLeft + plotW + 6, yBot - 6, dpi);

        // Bottom X-axis time markers
        DrawLabel(dc, "-30s", padLeft, yBot + 2, dpi);
        DrawLabel(dc, "-20s", padLeft + plotW * (1.0 / 3.0) - 10, yBot + 2, dpi);
        DrawLabel(dc, "-10s", padLeft + plotW * (2.0 / 3.0) - 10, yBot + 2, dpi);
        DrawLabel(dc, "now", padLeft + plotW - 18, yBot + 2, dpi);

        // Draw Read curve first, Write curve on top (since write bursts are typically smaller and sharper)
        DrawSeries(dc, ReadSamples, padLeft, padTop, plotW, plotH, maxVal, ReadPen, ReadFill, ReadDotBrush);
        DrawSeries(dc, WriteSamples, padLeft, padTop, plotW, plotH, maxVal, WritePen, WriteFill, WriteDotBrush);
    }

    private void DrawLabel(DrawingContext dc, string text, double x, double y, double dpi)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            AxisTypeface,
            9.5,
            AxisLabelBrush,
            dpi);
        dc.DrawText(ft, new Point(x, y));
    }

    private static void DrawSeries(
        DrawingContext dc,
        IReadOnlyList<double>? samples,
        double left,
        double top,
        double width,
        double height,
        double maxVal,
        Pen stroke,
        Brush fill,
        Brush dotBrush)
    {
        if (samples == null || samples.Count < 2)
            return;

        int n = samples.Count;
        double bottom = top + height;
        double dx = width / (n - 1);

        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();
        bool hasNonZero = false;
        double lastX = left;
        double lastY = bottom;

        using (StreamGeometryContext lc = lineGeo.Open())
        using (StreamGeometryContext fc = fillGeo.Open())
        {
            for (int i = 0; i < n; i++)
            {
                double val = samples[i];
                if (val > 0.5)
                    hasNonZero = true;

                double norm = Math.Clamp(val / maxVal, 0.0, 1.0);
                double x = left + i * dx;
                double y = bottom - (norm * height);

                if (i == 0)
                {
                    lc.BeginFigure(new Point(x, y), isFilled: false, isClosed: false);
                    fc.BeginFigure(new Point(x, bottom), isFilled: true, isClosed: true);
                    fc.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: false);
                }
                else
                {
                    lc.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: true);
                    fc.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: true);
                }

                lastX = x;
                lastY = y;
            }

            fc.LineTo(new Point(lastX, bottom), isStroked: false, isSmoothJoin: false);
        }

        if (!hasNonZero)
            return;

        lineGeo.Freeze();
        fillGeo.Freeze();

        dc.DrawGeometry(fill, null, fillGeo);
        dc.DrawGeometry(null, stroke, lineGeo);

        if (samples[n - 1] > 0.5)
        {
            dc.DrawEllipse(dotBrush, null, new Point(lastX, lastY), 3.0, 3.0);
        }
    }
}
