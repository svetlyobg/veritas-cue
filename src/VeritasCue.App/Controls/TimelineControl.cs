using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VeritasCue.App.Converters;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Models;

namespace VeritasCue.App.Controls;

/// <summary>
/// Custom <see cref="FrameworkElement"/> rendering speaker turns (with overlap hatching),
/// multi-lane cue bars (SPEC §3.4 colors and severity opacities), time ruler, playhead,
/// click-to-seek, mouse-wheel zoom, speaker-turn context menu, and hover tooltips.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    private const double LabelColumnWidth = 96.0;
    private const double RulerHeight = 20.0;
    private const double SpeakerLaneHeight = 16.0;
    private const double CueLaneHeight = 22.0;
    private const double LaneGap = 3.0;

    private static readonly DrawingBrush OverlapHatchBrush = CreateOverlapHatchBrush();

    private readonly List<(Rect Bounds, Cue Cue)> _hitRects = [];
    private readonly List<(Rect Bounds, SpeakerTurn Turn)> _turnHitRects = [];
    private readonly List<(Rect Bounds, TimeRange Range)> _overlapHitRects = [];
    private readonly ToolTip _hoverTip = new();

    public static readonly DependencyProperty DurationSecProperty = DependencyProperty.Register(
        nameof(DurationSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PositionSecProperty = DependencyProperty.Register(
        nameof(PositionSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ViewStartSecProperty = DependencyProperty.Register(
        nameof(ViewStartSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LanesProperty = DependencyProperty.Register(
        nameof(Lanes), typeof(IReadOnlyList<TimelineLane>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CuesProperty = DependencyProperty.Register(
        nameof(Cues), typeof(IReadOnlyList<Cue>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpeakerTurnsProperty = DependencyProperty.Register(
        nameof(SpeakerTurns), typeof(IReadOnlyList<SpeakerTurn>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpeakerColorsProperty = DependencyProperty.Register(
        nameof(SpeakerColors), typeof(IReadOnlyDictionary<string, string>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpeakerLabelsProperty = DependencyProperty.Register(
        nameof(SpeakerLabels), typeof(IReadOnlyDictionary<string, string?>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedCueProperty = DependencyProperty.Register(
        nameof(SelectedCue), typeof(Cue), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public event Action<double>? SeekRequested;
    public event Action<Cue>? CueSelected;
    public event Action<SpeakerTurn, Point>? SpeakerTurnRightClicked;

    public TimelineControl()
    {
        ClipToBounds = true;
        ToolTipService.SetInitialShowDelay(this, 100);
        ToolTip = _hoverTip;
        _hoverTip.Visibility = Visibility.Collapsed;
    }

    public double DurationSec
    {
        get => (double)GetValue(DurationSecProperty);
        set => SetValue(DurationSecProperty, value);
    }

    public double PositionSec
    {
        get => (double)GetValue(PositionSecProperty);
        set => SetValue(PositionSecProperty, value);
    }

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public double ViewStartSec
    {
        get => (double)GetValue(ViewStartSecProperty);
        set => SetValue(ViewStartSecProperty, value);
    }

    public IReadOnlyList<TimelineLane>? Lanes
    {
        get => (IReadOnlyList<TimelineLane>?)GetValue(LanesProperty);
        set => SetValue(LanesProperty, value);
    }

    public IReadOnlyList<Cue>? Cues
    {
        get => (IReadOnlyList<Cue>?)GetValue(CuesProperty);
        set => SetValue(CuesProperty, value);
    }

    public IReadOnlyList<SpeakerTurn>? SpeakerTurns
    {
        get => (IReadOnlyList<SpeakerTurn>?)GetValue(SpeakerTurnsProperty);
        set => SetValue(SpeakerTurnsProperty, value);
    }

    public IReadOnlyDictionary<string, string>? SpeakerColors
    {
        get => (IReadOnlyDictionary<string, string>?)GetValue(SpeakerColorsProperty);
        set => SetValue(SpeakerColorsProperty, value);
    }

    public IReadOnlyDictionary<string, string?>? SpeakerLabels
    {
        get => (IReadOnlyDictionary<string, string?>?)GetValue(SpeakerLabelsProperty);
        set => SetValue(SpeakerLabelsProperty, value);
    }

    public Cue? SelectedCue
    {
        get => (Cue?)GetValue(SelectedCueProperty);
        set => SetValue(SelectedCueProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int laneCount = Lanes?.Count ?? 5;
        bool hasSpeakers = SpeakerTurns is { Count: > 0 };
        double height = RulerHeight + (hasSpeakers ? SpeakerLaneHeight + LaneGap : 0.0) +
                        (laneCount * (CueLaneHeight + LaneGap)) + 8.0;
        double width = double.IsInfinity(availableSize.Width) ? 600.0 : availableSize.Width;
        return new Size(width, Math.Max(120.0, height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _hitRects.Clear();
        _turnHitRects.Clear();
        _overlapHitRects.Clear();

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= LabelColumnWidth + 10 || height <= RulerHeight)
        {
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface("Segoe UI");

        // Background
        dc.DrawRectangle(CreateBrush("#181A1F"), null, new Rect(0, 0, width, height));
        dc.DrawRectangle(CreateBrush("#1F2229"), null, new Rect(0, 0, LabelColumnWidth, height));

        double trackWidth = width - LabelColumnWidth - 8.0;
        double duration = Math.Max(1.0, DurationSec);
        double zoom = Math.Clamp(Zoom, 1.0, 20.0);
        double visibleDur = duration / zoom;
        double viewStart = Math.Clamp(ViewStartSec, 0.0, Math.Max(0.0, duration - visibleDur));
        double viewEnd = viewStart + visibleDur;

        double TimeToX(double sec) => LabelColumnWidth + ((sec - viewStart) / visibleDur) * trackWidth;

        // Ruler
        var rulerPen = new Pen(CreateBrush("#343944"), 1.0);
        dc.DrawLine(rulerPen, new Point(0, RulerHeight), new Point(width, RulerHeight));

        double tickStep = ChooseTickStep(visibleDur);
        double firstTick = Math.Ceiling(viewStart / tickStep) * tickStep;
        Brush textBrush = CreateBrush("#A0A8B8");
        for (double t = firstTick; t <= viewEnd + 1e-6; t += tickStep)
        {
            double x = TimeToX(t);
            dc.DrawLine(rulerPen, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
            var ft = new FormattedText(
                SecondsToTimestampConverter.Format(t),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                10.0,
                textBrush,
                dpi);
            dc.DrawText(ft, new Point(x + 2, 3));
        }

        double y = RulerHeight + 3.0;

        // Thin Speakers lane (SPEC §7 M7 item 5)
        if (SpeakerTurns is { Count: > 0 } turns)
        {
            DrawLaneLabel(dc, "Speakers", y, SpeakerLaneHeight, typeface, textBrush, dpi);
            dc.DrawRectangle(CreateBrush("#20242C"), null, new Rect(LabelColumnWidth, y, trackWidth, SpeakerLaneHeight));

            foreach (SpeakerTurn turn in turns)
            {
                if (turn.EndSec < viewStart || turn.StartSec > viewEnd)
                {
                    continue;
                }

                double x1 = Math.Max(LabelColumnWidth, TimeToX(turn.StartSec));
                double x2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(turn.EndSec));
                if (x2 - x1 < 1.5)
                {
                    x2 = x1 + 1.5;
                }

                string hex = SpeakerColors is not null && SpeakerColors.TryGetValue(turn.Speaker, out string? c)
                    ? c
                    : "#5C7CFA";
                var turnRect = new Rect(x1, y + 2, x2 - x1, SpeakerLaneHeight - 4);
                dc.DrawRectangle(CreateBrush(hex, 0.78), null, turnRect);
                _turnHitRects.Add((turnRect, turn));
            }

            // Draw diagonal hatching over overlapping speech intervals (M7.1 item 9)
            IReadOnlyList<TimeRange> overlaps = InterruptionCounter.ComputeOverlapIntervals(turns);
            Pen overlapBorder = new(CreateBrush("#F9C74F", 0.85), 1.0);
            overlapBorder.Freeze();
            foreach (TimeRange ov in overlaps)
            {
                if (ov.EndSec < viewStart || ov.StartSec > viewEnd)
                {
                    continue;
                }

                double ox1 = Math.Max(LabelColumnWidth, TimeToX(ov.StartSec));
                double ox2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(ov.EndSec));
                if (ox2 - ox1 < 2.0)
                {
                    ox2 = ox1 + 2.0;
                }

                var ovRect = new Rect(ox1, y + 1, ox2 - ox1, SpeakerLaneHeight - 2);
                dc.DrawRectangle(OverlapHatchBrush, overlapBorder, ovRect);
                _overlapHitRects.Add((ovRect, ov));
            }

            y += SpeakerLaneHeight + LaneGap;
        }

        // Cue lanes
        Dictionary<string, Cue> cueMap = Cues?.ToDictionary(c => c.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, Cue>(StringComparer.Ordinal);

        IReadOnlyList<TimelineLane> lanes = Lanes ?? [];
        foreach (TimelineLane lane in lanes)
        {
            DrawLaneLabel(dc, lane.Name, y, CueLaneHeight, typeface, CreateBrush("#D4D8E2"), dpi);
            dc.DrawRectangle(CreateBrush("#22262F"), null, new Rect(LabelColumnWidth, y, trackWidth, CueLaneHeight));

            foreach (string cueId in lane.CueIds)
            {
                if (!cueMap.TryGetValue(cueId, out Cue? cue))
                {
                    continue;
                }

                if (cue.EndSec < viewStart || cue.StartSec > viewEnd)
                {
                    continue;
                }

                double x1 = Math.Max(LabelColumnWidth, TimeToX(cue.StartSec));
                double x2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(cue.EndSec));
                if (x2 - x1 < 4.0)
                {
                    x2 = Math.Min(LabelColumnWidth + trackWidth, x1 + 4.0);
                }

                double opacity = cue.Severity switch
                {
                    Severity.High => 1.0,
                    Severity.Medium => 0.70,
                    _ => 0.45,
                };

                var rect = new Rect(x1, y + 3, x2 - x1, CueLaneHeight - 6);
                Brush fill = CreateBrush(lane.ColorHex, opacity);
                Pen? border = SelectedCue is not null && string.Equals(SelectedCue.Id, cue.Id, StringComparison.Ordinal)
                    ? new Pen(Brushes.White, 1.5)
                    : null;

                dc.DrawRoundedRectangle(fill, border, rect, 2.0, 2.0);
                _hitRects.Add((rect, cue));
            }

            y += CueLaneHeight + LaneGap;
        }

        // Playhead
        if (PositionSec >= viewStart && PositionSec <= viewEnd && DurationSec > 0)
        {
            double px = TimeToX(PositionSec);
            var playheadPen = new Pen(CreateBrush("#FFFFFF"), 1.5);
            dc.DrawLine(playheadPen, new Point(px, 0), new Point(px, height));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Point pos = e.GetPosition(this);
        if (pos.X < LabelColumnWidth || DurationSec <= 0)
        {
            return;
        }

        foreach (var (rect, cue) in _hitRects)
        {
            if (rect.Contains(pos))
            {
                SelectedCue = cue;
                CueSelected?.Invoke(cue);
                SeekRequested?.Invoke(cue.StartSec);
                return;
            }
        }

        double targetSec = XToTime(pos.X);
        SeekRequested?.Invoke(targetSec);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Point pos = e.GetPosition(this);
        for (int i = _turnHitRects.Count - 1; i >= 0; i--)
        {
            (Rect rect, SpeakerTurn turn) = _turnHitRects[i];
            if (rect.Contains(pos))
            {
                SpeakerTurnRightClicked?.Invoke(turn, pos);
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pos = e.GetPosition(this);
        foreach (var (rect, cue) in _hitRects)
        {
            if (rect.Contains(pos))
            {
                string spkSuffix = !string.IsNullOrWhiteSpace(cue.Speaker)
                    ? $" · {FormatSpeaker(cue.Speaker)}"
                    : string.Empty;
                _hoverTip.Content = FormattableString.Invariant(
                    $"[{SecondsToTimestampConverter.Format(cue.StartSec)}–{SecondsToTimestampConverter.Format(cue.EndSec)}] {cue.Category} ({cue.Severity}, conf {cue.Confidence:0.00}){spkSuffix}\n{cue.Title}");
                _hoverTip.Visibility = Visibility.Visible;
                _hoverTip.IsOpen = true;
                Cursor = Cursors.Hand;
                return;
            }
        }

        foreach (var (rect, ov) in _overlapHitRects)
        {
            if (rect.Contains(pos))
            {
                _hoverTip.Content = FormattableString.Invariant(
                    $"[{SecondsToTimestampConverter.Format(ov.StartSec)}–{SecondsToTimestampConverter.Format(ov.EndSec)}] Overlapping speech\nAcoustic cues disabled; words of quieter speaker may be missing.");
                _hoverTip.Visibility = Visibility.Visible;
                _hoverTip.IsOpen = true;
                Cursor = Cursors.Arrow;
                return;
            }
        }

        for (int i = _turnHitRects.Count - 1; i >= 0; i--)
        {
            (Rect rect, SpeakerTurn turn) = _turnHitRects[i];
            if (rect.Contains(pos))
            {
                _hoverTip.Content = FormattableString.Invariant(
                    $"[{SecondsToTimestampConverter.Format(turn.StartSec)}–{SecondsToTimestampConverter.Format(turn.EndSec)}] {FormatSpeaker(turn.Speaker)}\nRight-click to reassign speaker");
                _hoverTip.Visibility = Visibility.Visible;
                _hoverTip.IsOpen = true;
                Cursor = Cursors.Hand;
                return;
            }
        }

        _hoverTip.IsOpen = false;
        _hoverTip.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Arrow;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverTip.IsOpen = false;
        _hoverTip.Visibility = Visibility.Collapsed;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (DurationSec <= 0)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            double visible = DurationSec / Math.Clamp(Zoom, 1.0, 20.0);
            double shift = (e.Delta > 0 ? -0.15 : 0.15) * visible;
            ViewStartSec = Math.Clamp(ViewStartSec + shift, 0.0, Math.Max(0.0, DurationSec - visible));
            e.Handled = true;
            return;
        }

        double oldZoom = Math.Clamp(Zoom, 1.0, 20.0);
        double factor = e.Delta > 0 ? 1.25 : 0.8;
        double newZoom = Math.Clamp(oldZoom * factor, 1.0, 20.0);

        Point pos = e.GetPosition(this);
        double anchorTime = XToTime(pos.X);
        double trackWidth = Math.Max(1.0, ActualWidth - LabelColumnWidth - 8.0);
        double frac = Math.Clamp((pos.X - LabelColumnWidth) / trackWidth, 0.0, 1.0);
        double newVisible = DurationSec / newZoom;

        Zoom = newZoom;
        ViewStartSec = Math.Clamp(anchorTime - (frac * newVisible), 0.0, Math.Max(0.0, DurationSec - newVisible));
        e.Handled = true;
    }

    private double XToTime(double x)
    {
        double trackWidth = Math.Max(1.0, ActualWidth - LabelColumnWidth - 8.0);
        double duration = Math.Max(1.0, DurationSec);
        double zoom = Math.Clamp(Zoom, 1.0, 20.0);
        double visibleDur = duration / zoom;
        double viewStart = Math.Clamp(ViewStartSec, 0.0, Math.Max(0.0, duration - visibleDur));
        double frac = Math.Clamp((x - LabelColumnWidth) / trackWidth, 0.0, 1.0);
        return Math.Clamp(viewStart + (frac * visibleDur), 0.0, duration);
    }

    private static void DrawLaneLabel(
        DrawingContext dc,
        string label,
        double y,
        double laneHeight,
        Typeface typeface,
        Brush brush,
        double dpi)
    {
        var ft = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            11.0,
            brush,
            dpi);
        dc.DrawText(ft, new Point(8, y + ((laneHeight - ft.Height) * 0.5)));
    }

    private static double ChooseTickStep(double visibleDur)
    {
        double[] steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        foreach (double s in steps)
        {
            if (visibleDur / s <= 12.0)
            {
                return s;
            }
        }

        return 600.0;
    }

    private string FormatSpeaker(string speakerId)
    {
        if (SpeakerLabels is not null &&
            SpeakerLabels.TryGetValue(speakerId, out string? label) &&
            !string.IsNullOrWhiteSpace(label))
        {
            return $"{speakerId} ({label})";
        }

        return speakerId;
    }

    private static DrawingBrush CreateOverlapHatchBrush()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            CreateBrush("#F9C74F", 0.22),
            null,
            new RectangleGeometry(new Rect(0, 0, 8, 8))));

        var hatchPen = new Pen(CreateBrush("#F9C74F", 0.9), 1.4);
        hatchPen.Freeze();
        group.Children.Add(new GeometryDrawing(null, hatchPen, new LineGeometry(new Point(0, 8), new Point(8, 0))));
        group.Children.Add(new GeometryDrawing(null, hatchPen, new LineGeometry(new Point(-4, 4), new Point(4, -4))));
        group.Children.Add(new GeometryDrawing(null, hatchPen, new LineGeometry(new Point(4, 12), new Point(12, 4))));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 8, 8),
            ViewportUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateBrush(string hex, double opacity = 1.0)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        return brush;
    }
}
