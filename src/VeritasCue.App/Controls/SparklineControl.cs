using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace VeritasCue.App.Controls;

public readonly record struct SparklinePoint(double TimeSec, double? Value);

/// <summary>
/// Lightweight <see cref="FrameworkElement"/> rendering a live ±10 s sparkline around the playhead
/// with a dashed baseline reference and center playhead marker (SPEC §7 M7.5 item 3).
/// </summary>
public sealed class SparklineControl : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<SparklinePoint>), typeof(SparklineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PositionSecProperty = DependencyProperty.Register(
        nameof(PositionSec), typeof(double), typeof(SparklineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WindowHalfSecProperty = DependencyProperty.Register(
        nameof(WindowHalfSec), typeof(double), typeof(SparklineControl),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BaselineValueProperty = DependencyProperty.Register(
        nameof(BaselineValue), typeof(double?), typeof(SparklineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineColorHexProperty = DependencyProperty.Register(
        nameof(LineColorHex), typeof(string), typeof(SparklineControl),
        new FrameworkPropertyMetadata("#48BFE3", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinValueProperty = DependencyProperty.Register(
        nameof(MinValue), typeof(double), typeof(SparklineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(SparklineControl),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitSuffixProperty = DependencyProperty.Register(
        nameof(UnitSuffix), typeof(string), typeof(SparklineControl),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<SparklinePoint>? Points
    {
        get => (IReadOnlyList<SparklinePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public double PositionSec
    {
        get => (double)GetValue(PositionSecProperty);
        set => SetValue(PositionSecProperty, value);
    }

    public double WindowHalfSec
    {
        get => (double)GetValue(WindowHalfSecProperty);
        set => SetValue(WindowHalfSecProperty, value);
    }

    public double? BaselineValue
    {
        get => (double?)GetValue(BaselineValueProperty);
        set => SetValue(BaselineValueProperty, value);
    }

    public string LineColorHex
    {
        get => (string)GetValue(LineColorHexProperty);
        set => SetValue(LineColorHexProperty, value);
    }

    public double MinValue
    {
        get => (double)GetValue(MinValueProperty);
        set => SetValue(MinValueProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    public string UnitSuffix
    {
        get => (string)GetValue(UnitSuffixProperty);
        set => SetValue(UnitSuffixProperty, value);
    }

    private static readonly Brush BgBrush = FreezeBrush("#13161D");
    private static readonly Pen BorderPen = FreezePen("#2B303B", 1.0);
    private static readonly Pen PlayheadPen = FreezePen("#FFFFFF", 1.0, 0.7);
    private static readonly Pen BaselinePen = FreezeDashedPen("#9AA4B8", 1.0, 0.75);
    private static readonly Brush AxisTextBrush = FreezeBrush("#6F7A90");

    public SparklineControl()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 16)
        {
            return;
        }

        dc.DrawRoundedRectangle(BgBrush, BorderPen, new Rect(0.5, 0.5, w - 1, h - 1), 3, 3);

        double half = Math.Max(1.0, WindowHalfSec);
        double tStart = PositionSec - half;
        double tEnd = PositionSec + half;
        double padY = 4.0;
        double plotH = Math.Max(4.0, h - (2 * padY));

        double minV = MinValue;
        double maxV = Math.Max(minV + 1e-3, MaxValue);

        double ValueToY(double val)
        {
            double norm = Math.Clamp((val - minV) / (maxV - minV), 0.0, 1.0);
            return padY + ((1.0 - norm) * plotH);
        }

        double TimeToX(double t) => ((t - tStart) / (tEnd - tStart)) * w;

        // Dashed baseline reference
        if (BaselineValue is double bl && bl >= minV && bl <= maxV)
        {
            double by = ValueToY(bl);
            dc.DrawLine(BaselinePen, new Point(2, by), new Point(w - 2, by));
        }

        // Data series polyline
        IReadOnlyList<SparklinePoint>? pts = Points;
        if (pts is { Count: > 0 })
        {
            Pen linePen = FreezePen(LineColorHex, 1.6);
            int idx = FindFirstIndex(pts, tStart - 1.0);
            Point? prev = null;

            for (int i = idx; i < pts.Count; i++)
            {
                SparklinePoint p = pts[i];
                if (p.TimeSec > tEnd + 1.0)
                {
                    break;
                }

                if (p.Value is double v)
                {
                    var cur = new Point(TimeToX(p.TimeSec), ValueToY(v));
                    if (prev.HasValue)
                    {
                        dc.DrawLine(linePen, prev.Value, cur);
                    }

                    prev = cur;
                }
                else
                {
                    prev = null;
                }
            }
        }

        // Center playhead (0 s)
        double cx = w * 0.5;
        dc.DrawLine(PlayheadPen, new Point(cx, 2), new Point(cx, h - 2));

        // Subtle min/max labels on left
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var tf = new Typeface("Segoe UI");
        var maxFt = new FormattedText(
            FormattableString.Invariant($"{maxV:0}{UnitSuffix}"),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            tf,
            9.0,
            AxisTextBrush,
            dpi);
        dc.DrawText(maxFt, new Point(4, 2));
    }

    private static int FindFirstIndex(IReadOnlyList<SparklinePoint> pts, double targetSec)
    {
        int lo = 0;
        int hi = pts.Count - 1;
        int ans = pts.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (pts[mid].TimeSec >= targetSec)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return Math.Max(0, ans - 1);
    }

    private static SolidColorBrush FreezeBrush(string hex, double opacity = 1.0)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c) { Opacity = opacity };
        b.Freeze();
        return b;
    }

    private static Pen FreezePen(string hex, double thickness, double opacity = 1.0)
    {
        var p = new Pen(FreezeBrush(hex, opacity), thickness);
        p.Freeze();
        return p;
    }

    private static Pen FreezeDashedPen(string hex, double thickness, double opacity = 1.0)
    {
        var p = new Pen(FreezeBrush(hex, opacity), thickness) { DashStyle = DashStyles.Dash };
        p.Freeze();
        return p;
    }
}
