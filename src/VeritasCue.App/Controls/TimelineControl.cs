using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VeritasCue.Acoustics;
using VeritasCue.App.Converters;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Models;

namespace VeritasCue.App.Controls;

/// <summary>
/// NLE-style multi-track timeline control (SPEC §7 M7.5 item 1):
/// per-speaker tracks with word blocks &amp; overlap hatching, precomputed waveform track (<c>waveform.bin</c>),
/// precomputed spectrogram PNG tiles with overlaid F0 contour, and cue tracks with short-text chips
/// collapsing cleanly to colour bars when narrow. Virtualized for ≥ 30 fps on 1-hour jobs.
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    private const double LabelColumnWidth = 112.0;
    private const double RulerHeight = 20.0;
    private const double SubjectLaneHeight = 20.0;
    private const double SpeakerTrackHeight = 24.0;
    private const double WaveformTrackHeight = 36.0;
    private const double SpectrogramTrackHeight = 52.0;
    private const double VisionSignalTrackHeight = 20.0;
    private const double CueLaneHeight = 22.0;
    private const double LaneGap = 3.0;
    private const double MinVisibleWindowSec = 5.0;
    private const double MinSubjectDragPx = 4.0;
    private const double MinSubjectRangeSec = 0.25;
    private const int MaxCachedTiles = 8;
    private const int WmMouseHWheel = 0x020E;

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.Ordinal);
    // Must be initialized after BrushCache: CreateOverlapHatchBrush uses GetBrush.
    private static readonly DrawingBrush OverlapHatchBrush = CreateOverlapHatchBrush();
    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface BoldTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly Dictionary<string, BitmapImage> _tileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _tileCacheOrder = new();

    private readonly List<(Rect Bounds, Cue Cue)> _hitRects = [];
    private readonly List<(Rect Bounds, SpeakerTurn Turn)> _turnHitRects = [];
    private readonly List<(Rect Bounds, TimeRange Range)> _overlapHitRects = [];
    private readonly ToolTip _hoverTip = new();

    private IReadOnlyList<TimeRange> _cachedOverlaps = [];
    private IReadOnlyList<SpeakerTurn>? _cachedOverlapSource;
    private HwndSource? _hwndSource;
    private Rect _subjectLaneRect;
    private bool _isDraggingSubjectRange;
    private bool _dragIsMark;
    private double _dragStartX;
    private double _dragStartSec;
    private double _dragCurrentSec;

    public static readonly DependencyProperty DurationSecProperty = DependencyProperty.Register(
        nameof(DurationSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PositionSecProperty = DependencyProperty.Register(
        nameof(PositionSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ViewStartSecProperty = DependencyProperty.Register(
        nameof(ViewStartSec), typeof(double), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty LanesProperty = DependencyProperty.Register(
        nameof(Lanes), typeof(IReadOnlyList<TimelineLane>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CuesProperty = DependencyProperty.Register(
        nameof(Cues), typeof(IReadOnlyList<Cue>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpeakersProperty = DependencyProperty.Register(
        nameof(Speakers), typeof(IReadOnlyList<SpeakerInfo>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SubjectSpeakerProperty = DependencyProperty.Register(
        nameof(SubjectSpeaker), typeof(string), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpeakerTurnsProperty = DependencyProperty.Register(
        nameof(SpeakerTurns), typeof(IReadOnlyList<SpeakerTurn>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IReadOnlyList<TranscriptSegment>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AcousticWindowsProperty = DependencyProperty.Register(
        nameof(AcousticWindows), typeof(IReadOnlyList<AcousticFrameSummary>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty VisionSamplesProperty = DependencyProperty.Register(
        nameof(VisionSamples), typeof(IReadOnlyList<VisionSample>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ShowVisionTracksProperty = DependencyProperty.Register(
        nameof(ShowVisionTracks), typeof(bool), typeof(TimelineControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty WaveformProperty = DependencyProperty.Register(
        nameof(Waveform), typeof(WaveformData), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpectrogramTilesProperty = DependencyProperty.Register(
        nameof(SpectrogramTiles), typeof(IReadOnlyList<SpectrogramTileInfo>), typeof(TimelineControl),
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

    public static readonly DependencyProperty SubjectRangesProperty = DependencyProperty.Register(
        nameof(SubjectRanges), typeof(IReadOnlyList<TimeRange>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public event Action<double>? SeekRequested;
    public event Action<Cue>? CueSelected;
    public event Action<SpeakerTurn, Point>? SpeakerTurnRightClicked;
    public event Action<int, bool>? PanRequested;
    public event Action<double, double>? ZoomAtAnchorRequested;
    public event Action<bool, double, double>? SubjectRangeDragCompleted;

    public TimelineControl()
    {
        ClipToBounds = true;
        ToolTipService.SetInitialShowDelay(this, 100);
        ToolTip = _hoverTip;
        _hoverTip.Visibility = Visibility.Collapsed;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DetachHwndHook();
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(WndProc);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHwndHook();
    }

    private void DetachHwndHook()
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmMouseHWheel || handled || !IsVisible || !IsMouseOver || DurationSec <= 0)
        {
            return IntPtr.Zero;
        }

        int wheelDelta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
        if (wheelDelta == 0)
        {
            return IntPtr.Zero;
        }

        HandlePanWheel(wheelDelta, invertDirection: false);
        handled = true;
        return IntPtr.Zero;
    }

    public double DurationSec { get => (double)GetValue(DurationSecProperty); set => SetValue(DurationSecProperty, value); }
    public double PositionSec { get => (double)GetValue(PositionSecProperty); set => SetValue(PositionSecProperty, value); }
    public double Zoom { get => (double)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    public double ViewStartSec { get => (double)GetValue(ViewStartSecProperty); set => SetValue(ViewStartSecProperty, value); }
    public IReadOnlyList<TimelineLane>? Lanes { get => (IReadOnlyList<TimelineLane>?)GetValue(LanesProperty); set => SetValue(LanesProperty, value); }
    public IReadOnlyList<Cue>? Cues { get => (IReadOnlyList<Cue>?)GetValue(CuesProperty); set => SetValue(CuesProperty, value); }
    public IReadOnlyList<SpeakerInfo>? Speakers { get => (IReadOnlyList<SpeakerInfo>?)GetValue(SpeakersProperty); set => SetValue(SpeakersProperty, value); }
    public string? SubjectSpeaker { get => (string?)GetValue(SubjectSpeakerProperty); set => SetValue(SubjectSpeakerProperty, value); }
    public IReadOnlyList<SpeakerTurn>? SpeakerTurns { get => (IReadOnlyList<SpeakerTurn>?)GetValue(SpeakerTurnsProperty); set => SetValue(SpeakerTurnsProperty, value); }
    public IReadOnlyList<TranscriptSegment>? Segments { get => (IReadOnlyList<TranscriptSegment>?)GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public IReadOnlyList<AcousticFrameSummary>? AcousticWindows { get => (IReadOnlyList<AcousticFrameSummary>?)GetValue(AcousticWindowsProperty); set => SetValue(AcousticWindowsProperty, value); }
    public IReadOnlyList<VisionSample>? VisionSamples { get => (IReadOnlyList<VisionSample>?)GetValue(VisionSamplesProperty); set => SetValue(VisionSamplesProperty, value); }
    public bool ShowVisionTracks { get => (bool)GetValue(ShowVisionTracksProperty); set => SetValue(ShowVisionTracksProperty, value); }
    public WaveformData? Waveform { get => (WaveformData?)GetValue(WaveformProperty); set => SetValue(WaveformProperty, value); }
    public IReadOnlyList<SpectrogramTileInfo>? SpectrogramTiles { get => (IReadOnlyList<SpectrogramTileInfo>?)GetValue(SpectrogramTilesProperty); set => SetValue(SpectrogramTilesProperty, value); }
    public IReadOnlyDictionary<string, string>? SpeakerColors { get => (IReadOnlyDictionary<string, string>?)GetValue(SpeakerColorsProperty); set => SetValue(SpeakerColorsProperty, value); }
    public IReadOnlyDictionary<string, string?>? SpeakerLabels { get => (IReadOnlyDictionary<string, string?>?)GetValue(SpeakerLabelsProperty); set => SetValue(SpeakerLabelsProperty, value); }
    public Cue? SelectedCue { get => (Cue?)GetValue(SelectedCueProperty); set => SetValue(SelectedCueProperty, value); }
    public IReadOnlyList<TimeRange>? SubjectRanges { get => (IReadOnlyList<TimeRange>?)GetValue(SubjectRangesProperty); set => SetValue(SubjectRangesProperty, value); }

    private double MaxZoom => DurationSec > MinVisibleWindowSec
        ? Math.Max(1.0, DurationSec / MinVisibleWindowSec)
        : 1.0;

    protected override Size MeasureOverride(Size availableSize)
    {
        int speakerTrackCount = GetOrderedSpeakerIds().Count;
        int laneCount = Lanes?.Count ?? 5;
        bool hasWaveform = Waveform is { PeakCount: > 0 };
        bool hasSpec = SpectrogramTiles is { Count: > 0 } || AcousticWindows is { Count: > 0 };
        bool hasVision = ShowVisionTracks && VisionSamples is { Count: > 0 };

        double height = RulerHeight + 4.0 +
                        (SubjectLaneHeight + LaneGap) +
                        (speakerTrackCount * (SpeakerTrackHeight + LaneGap)) +
                        (hasWaveform ? WaveformTrackHeight + LaneGap : 0.0) +
                        (hasSpec ? SpectrogramTrackHeight + LaneGap : 0.0) +
                        (hasVision ? 3.0 * (VisionSignalTrackHeight + LaneGap) : 0.0) +
                        (laneCount * (CueLaneHeight + LaneGap)) + 8.0;

        double width = double.IsInfinity(availableSize.Width) ? 700.0 : availableSize.Width;
        return new Size(width, Math.Max(160.0, height));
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

        // Background
        dc.DrawRectangle(GetBrush("#14171D"), null, new Rect(0, 0, width, height));
        dc.DrawRectangle(GetBrush("#1D2028"), null, new Rect(0, 0, LabelColumnWidth, height));

        double trackWidth = width - LabelColumnWidth - 8.0;
        double duration = Math.Max(1.0, DurationSec);
        double zoom = Math.Clamp(Zoom, 1.0, MaxZoom);
        double visibleDur = duration / zoom;
        double viewStart = Math.Clamp(ViewStartSec, 0.0, Math.Max(0.0, duration - visibleDur));
        double viewEnd = viewStart + visibleDur;

        double TimeToX(double sec) => LabelColumnWidth + ((sec - viewStart) / visibleDur) * trackWidth;

        // 1. Time Ruler (mm:ss.f)
        var rulerPen = new Pen(GetBrush("#343944"), 1.0);
        rulerPen.Freeze();
        dc.DrawLine(rulerPen, new Point(0, RulerHeight), new Point(width, RulerHeight));

        double tickStep = ChooseTickStep(visibleDur);
        double firstTick = Math.Ceiling(viewStart / tickStep) * tickStep;
        Brush rulerTextBrush = GetBrush("#A0A8B8");
        for (double t = firstTick; t <= viewEnd + 1e-6; t += tickStep)
        {
            double x = TimeToX(t);
            dc.DrawLine(rulerPen, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
            var ft = new FormattedText(
                SecondsToTimestampConverter.Format(t),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                10.0,
                rulerTextBrush,
                dpi);
            dc.DrawText(ft, new Point(x + 2, 3));
        }

        double y = RulerHeight + 3.0;

        // 1b. Dedicated Manual Subject Range lane (M9.1 — drag to mark, Alt+drag or right-drag to unmark)
        bool hasManualRanges = SubjectRanges is { Count: > 0 };
        _subjectLaneRect = new Rect(LabelColumnWidth, y, trackWidth, SubjectLaneHeight);
        if (hasManualRanges)
        {
            dc.DrawRectangle(GetBrush("#1B2E24"), null, new Rect(0, y, LabelColumnWidth, SubjectLaneHeight));
        }

        DrawLaneLabel(
            dc,
            hasManualRanges ? "Subject (manual)" : "Subject",
            y,
            SubjectLaneHeight,
            hasManualRanges ? BoldTypeface : UiTypeface,
            hasManualRanges ? GetBrush("#69DB7C") : GetBrush("#9AA4B8"),
            dpi);

        dc.DrawRectangle(
            GetBrush(hasManualRanges ? "#16231C" : "#181C24"),
            null,
            _subjectLaneRect);

        if (hasManualRanges)
        {
            Brush rangeFill = GetBrush("#40C057", 0.45);
            Pen rangeBorder = new(GetBrush("#69DB7C", 0.9), 1.0);
            rangeBorder.Freeze();

            foreach (TimeRange r in SubjectRanges!)
            {
                if (r.EndSec < viewStart || r.StartSec > viewEnd)
                {
                    continue;
                }

                double rx1 = Math.Max(LabelColumnWidth, TimeToX(r.StartSec));
                double rx2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(r.EndSec));
                if (rx2 - rx1 < 2.0)
                {
                    rx2 = Math.Min(LabelColumnWidth + trackWidth, rx1 + 2.0);
                }

                dc.DrawRoundedRectangle(
                    rangeFill,
                    rangeBorder,
                    new Rect(rx1, y + 2, rx2 - rx1, SubjectLaneHeight - 4),
                    2.0,
                    2.0);
            }
        }
        else if (!_isDraggingSubjectRange && DurationSec > 0)
        {
            var hintFt = new FormattedText(
                "Drag to mark subject range · Alt+drag or right-drag to unmark",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                9.5,
                GetBrush("#626D82"),
                dpi)
            {
                MaxTextWidth = Math.Max(10.0, trackWidth - 12.0),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            dc.DrawText(hintFt, new Point(LabelColumnWidth + 6, y + ((SubjectLaneHeight - hintFt.Height) * 0.5)));
        }

        if (_isDraggingSubjectRange && DurationSec > 0)
        {
            double dStart = Math.Min(_dragStartSec, _dragCurrentSec);
            double dEnd = Math.Max(_dragStartSec, _dragCurrentSec);
            double dx1 = Math.Max(LabelColumnWidth, TimeToX(dStart));
            double dx2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(dEnd));
            if (dx2 - dx1 >= 1.0)
            {
                string previewHex = _dragIsMark ? "#40C057" : "#F94144";
                Brush previewFill = GetBrush(previewHex, 0.45);
                Pen previewPen = new(GetBrush(previewHex, 0.95), 1.2);
                previewPen.Freeze();
                dc.DrawRoundedRectangle(
                    previewFill,
                    previewPen,
                    new Rect(dx1, y + 1, dx2 - dx1, SubjectLaneHeight - 2),
                    2.0,
                    2.0);
            }
        }

        y += SubjectLaneHeight + LaneGap;

        // 2. Per-speaker tracks with word blocks & overlap hatching
        List<string> speakerIds = GetOrderedSpeakerIds();
        if (speakerIds.Count > 0)
        {
            IReadOnlyList<TimeRange> overlaps = GetOverlaps();
            IReadOnlyList<TranscriptSegment> segments = Segments ?? [];
            int firstSegIdx = FindFirstSegmentIndex(segments, viewStart);

            Pen wordBorderPen = new(GetBrush("#0E1015", 0.55), 0.75);
            wordBorderPen.Freeze();
            Pen overlapBorder = new(GetBrush("#F9C74F", 0.85), 1.0);
            overlapBorder.Freeze();
            Brush wordTextBrush = GetBrush("#F2F5FA");

            foreach (string spkId in speakerIds)
            {
                bool isSubject = string.Equals(spkId, SubjectSpeaker, StringComparison.Ordinal);
                string hex = SpeakerColors is not null && SpeakerColors.TryGetValue(spkId, out string? c)
                    ? c
                    : "#5C7CFA";

                // Label column
                if (isSubject)
                {
                    dc.DrawRectangle(GetBrush("#1B2E24"), null, new Rect(0, y, LabelColumnWidth, SpeakerTrackHeight));
                }

                string display = FormatShortSpeakerLabel(spkId, isSubject);
                DrawLaneLabel(
                    dc,
                    display,
                    y,
                    SpeakerTrackHeight,
                    isSubject ? BoldTypeface : UiTypeface,
                    isSubject ? GetBrush("#69DB7C") : GetBrush("#CFD6E3"),
                    dpi);

                // Track background
                dc.DrawRectangle(
                    GetBrush(isSubject ? "#192420" : "#1C2028"),
                    null,
                    new Rect(LabelColumnWidth, y, trackWidth, SpeakerTrackHeight));

                // Speaker turn clips
                if (SpeakerTurns is { Count: > 0 } turns)
                {
                    Brush turnFill = GetBrush(hex, isSubject ? 0.42 : 0.28);
                    Pen turnBorder = new(GetBrush(hex, 0.85), 1.0);
                    turnBorder.Freeze();

                    foreach (SpeakerTurn turn in turns)
                    {
                        if (!string.Equals(turn.Speaker, spkId, StringComparison.Ordinal) ||
                            turn.EndSec < viewStart || turn.StartSec > viewEnd)
                        {
                            continue;
                        }

                        double x1 = Math.Max(LabelColumnWidth, TimeToX(turn.StartSec));
                        double x2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(turn.EndSec));
                        if (x2 - x1 < 2.0)
                        {
                            x2 = Math.Min(LabelColumnWidth + trackWidth, x1 + 2.0);
                        }

                        var turnRect = new Rect(x1, y + 2, x2 - x1, SpeakerTrackHeight - 4);
                        dc.DrawRoundedRectangle(turnFill, turnBorder, turnRect, 2.0, 2.0);
                        _turnHitRects.Add((turnRect, turn));
                    }
                }

                // Word blocks inside this speaker's track (binary-searched to visible window)
                Brush wordFill = GetBrush(hex, isSubject ? 0.65 : 0.48);
                for (int sIdx = firstSegIdx; sIdx < segments.Count; sIdx++)
                {
                    TranscriptSegment seg = segments[sIdx];
                    if (seg.StartSec > viewEnd)
                    {
                        break;
                    }

                    string segSpk = seg.Speaker ?? "S1";
                    if (!string.Equals(segSpk, spkId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (TranscriptWord w in seg.Words)
                    {
                        if (w.EndSec < viewStart)
                        {
                            continue;
                        }

                        if (w.StartSec > viewEnd)
                        {
                            break;
                        }

                        double wx1 = Math.Max(LabelColumnWidth, TimeToX(w.StartSec));
                        double wx2 = Math.Min(LabelColumnWidth + trackWidth, TimeToX(w.EndSec));
                        double wWidth = wx2 - wx1;
                        if (wWidth < 1.2)
                        {
                            continue;
                        }

                        var wordRect = new Rect(wx1, y + 3, wWidth, SpeakerTrackHeight - 6);
                        dc.DrawRectangle(wordFill, wWidth >= 4.0 ? wordBorderPen : null, wordRect);

                        if (wWidth >= 26.0)
                        {
                            var ft = new FormattedText(
                                w.Text,
                                CultureInfo.InvariantCulture,
                                FlowDirection.LeftToRight,
                                UiTypeface,
                                9.5,
                                wordTextBrush,
                                dpi)
                            {
                                MaxTextWidth = Math.Max(4.0, wWidth - 4.0),
                                MaxLineCount = 1,
                                Trimming = TextTrimming.CharacterEllipsis,
                            };
                            dc.DrawText(ft, new Point(wx1 + 2, y + ((SpeakerTrackHeight - ft.Height) * 0.5)));
                        }
                    }
                }

                // Overlap hatching on this speaker track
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

                    var ovRect = new Rect(ox1, y + 1, ox2 - ox1, SpeakerTrackHeight - 2);
                    dc.DrawRectangle(OverlapHatchBrush, overlapBorder, ovRect);
                    _overlapHitRects.Add((ovRect, ov));
                }

                y += SpeakerTrackHeight + LaneGap;
            }
        }

        // 3. Waveform track (precomputed waveform.bin, 200 peaks/s)
        if (Waveform is { PeakCount: > 0 } wf)
        {
            DrawLaneLabel(dc, "Waveform", y, WaveformTrackHeight, UiTypeface, GetBrush("#9AA4B8"), dpi);
            dc.DrawRectangle(GetBrush("#12151C"), null, new Rect(LabelColumnWidth, y, trackWidth, WaveformTrackHeight));

            double midY = y + (WaveformTrackHeight * 0.5);
            double halfH = (WaveformTrackHeight * 0.5) - 2.0;

            Pen centerPen = new(GetBrush("#272C38"), 1.0);
            centerPen.Freeze();
            dc.DrawLine(centerPen, new Point(LabelColumnWidth, midY), new Point(LabelColumnWidth + trackWidth, midY));

            Pen wavePen = new(GetBrush("#56CFE1", 0.85), 1.0);
            wavePen.Freeze();

            int pxCount = Math.Max(1, (int)Math.Floor(trackWidth));
            double secPerPx = visibleDur / pxCount;
            int totalPeaks = wf.PeakCount;
            double pps = wf.PeaksPerSecond;

            for (int px = 0; px < pxCount; px++)
            {
                double t0 = viewStart + (px * secPerPx);
                double t1 = t0 + secPerPx;
                int p0 = Math.Clamp((int)Math.Floor(t0 * pps), 0, totalPeaks - 1);
                int p1 = Math.Clamp((int)Math.Ceiling(t1 * pps), p0 + 1, totalPeaks);

                float minV = 0f;
                float maxV = 0f;
                for (int p = p0; p < p1; p++)
                {
                    if (wf.MinPeaks[p] < minV)
                    {
                        minV = wf.MinPeaks[p];
                    }

                    if (wf.MaxPeaks[p] > maxV)
                    {
                        maxV = wf.MaxPeaks[p];
                    }
                }

                double yTop = midY - (Math.Clamp(maxV, 0f, 1f) * halfH);
                double yBot = midY - (Math.Clamp(minV, -1f, 0f) * halfH);
                if (yBot - yTop < 1.0)
                {
                    yBot = yTop + 1.0;
                }

                double x = LabelColumnWidth + px + 0.5;
                dc.DrawLine(wavePen, new Point(x, yTop), new Point(x, yBot));
            }

            y += WaveformTrackHeight + LaneGap;
        }

        // 4. Spectrogram + F0 contour track
        bool hasSpecTiles = SpectrogramTiles is { Count: > 0 };
        bool hasF0Windows = AcousticWindows is { Count: > 0 };
        if (hasSpecTiles || hasF0Windows)
        {
            DrawLaneLabel(dc, "Spec + F0", y, SpectrogramTrackHeight, UiTypeface, GetBrush("#9AA4B8"), dpi);
            var specRect = new Rect(LabelColumnWidth, y, trackWidth, SpectrogramTrackHeight);
            dc.DrawRectangle(GetBrush("#101219"), null, specRect);

            dc.PushClip(new RectangleGeometry(specRect));

            if (hasSpecTiles)
            {
                foreach (SpectrogramTileInfo tile in SpectrogramTiles!)
                {
                    if (tile.EndSec < viewStart || tile.StartSec > viewEnd)
                    {
                        continue;
                    }

                    BitmapImage? bmp = GetCachedTileBitmap(tile.FilePath);
                    if (bmp is null)
                    {
                        continue;
                    }

                    double tx1 = TimeToX(tile.StartSec);
                    double tx2 = TimeToX(tile.EndSec);
                    if (tx2 - tx1 > 0.5)
                    {
                        dc.DrawImage(bmp, new Rect(tx1, y, tx2 - tx1, SpectrogramTrackHeight));
                    }
                }
            }

            // F0 contour overlay (75–500 Hz mapped onto the spectrogram track)
            if (hasF0Windows)
            {
                IReadOnlyList<AcousticFrameSummary> wins = AcousticWindows!;
                int startIdx = FindFirstWindowIndex(wins, viewStart - 1.0);
                Pen f0Pen = new(GetBrush("#72EFDD", 0.92), 1.6);
                f0Pen.Freeze();
                Point? prev = null;

                for (int i = startIdx; i < wins.Count; i++)
                {
                    AcousticFrameSummary w = wins[i];
                    if (w.StartSec > viewEnd + 1.0)
                    {
                        break;
                    }

                    if (w.F0MedianHz is double f0 && f0 > 0)
                    {
                        double norm = Math.Clamp((f0 - 60.0) / (460.0 - 60.0), 0.0, 1.0);
                        double fy = y + SpectrogramTrackHeight - 3.0 - (norm * (SpectrogramTrackHeight - 6.0));
                        double fx = TimeToX(0.5 * (w.StartSec + w.EndSec));
                        var cur = new Point(fx, fy);
                        if (prev.HasValue && (cur.X - prev.Value.X) <= (trackWidth * 0.15))
                        {
                            dc.DrawLine(f0Pen, prev.Value, cur);
                        }

                        prev = cur;
                    }
                    else
                    {
                        prev = null;
                    }
                }
            }

            dc.Pop();
            y += SpectrogramTrackHeight + LaneGap;
        }

        // 4b. Vision signal tracks (Blink, Gaze, Head Motion) — shown only when Vision enabled & FaceCoverage >= 0.5
        if (ShowVisionTracks && VisionSamples is { Count: > 0 } vSamples)
        {
            int firstVIdx = FindFirstVisionSampleIndex(vSamples, viewStart - 0.5);

            // Track A: Blink / EAR
            DrawLaneLabel(dc, "Blink", y, VisionSignalTrackHeight, UiTypeface, GetBrush("#E0A8F0"), dpi);
            var blinkBg = new Rect(LabelColumnWidth, y, trackWidth, VisionSignalTrackHeight);
            dc.DrawRectangle(GetBrush("#16141F"), null, blinkBg);
            dc.PushClip(new RectangleGeometry(blinkBg));
            Pen earPen = new(GetBrush("#9D4EDD", 0.65), 1.0);
            earPen.Freeze();
            Pen blinkTickPen = new(GetBrush("#F72585", 0.95), 2.0);
            blinkTickPen.Freeze();
            Point? prevEar = null;
            for (int i = firstVIdx; i < vSamples.Count; i++)
            {
                VisionSample s = vSamples[i];
                if (s.TimeSec > viewEnd + 0.5)
                {
                    break;
                }

                double sx = TimeToX(s.TimeSec);
                if (s.IsBlink)
                {
                    dc.DrawLine(blinkTickPen, new Point(sx, y + 2), new Point(sx, y + VisionSignalTrackHeight - 2));
                }

                if (s.FaceFound && s.Ear.HasValue)
                {
                    double norm = Math.Clamp((s.Ear.Value - 0.10) / 0.30, 0.0, 1.0);
                    double ey = y + VisionSignalTrackHeight - 2.0 - (norm * (VisionSignalTrackHeight - 4.0));
                    var pt = new Point(sx, ey);
                    if (prevEar.HasValue && (pt.X - prevEar.Value.X) <= (trackWidth * 0.12))
                    {
                        dc.DrawLine(earPen, prevEar.Value, pt);
                    }

                    prevEar = pt;
                }
                else
                {
                    prevEar = null;
                }
            }

            dc.Pop();
            y += VisionSignalTrackHeight + LaneGap;

            // Track B: Approximate Gaze (horizontal offset)
            DrawLaneLabel(dc, "Gaze", y, VisionSignalTrackHeight, UiTypeface, GetBrush("#D4A8F8"), dpi);
            var gazeBg = new Rect(LabelColumnWidth, y, trackWidth, VisionSignalTrackHeight);
            dc.DrawRectangle(GetBrush("#15141F"), null, gazeBg);
            double gazeMidY = y + (VisionSignalTrackHeight * 0.5);
            Pen gazeMidPen = new(GetBrush("#2E2B3F"), 1.0);
            gazeMidPen.Freeze();
            dc.DrawLine(gazeMidPen, new Point(LabelColumnWidth, gazeMidY), new Point(LabelColumnWidth + trackWidth, gazeMidY));
            dc.PushClip(new RectangleGeometry(gazeBg));
            Pen gazePen = new(GetBrush("#C77DFF", 0.9), 1.3);
            gazePen.Freeze();
            Point? prevGaze = null;
            for (int i = firstVIdx; i < vSamples.Count; i++)
            {
                VisionSample s = vSamples[i];
                if (s.TimeSec > viewEnd + 0.5)
                {
                    break;
                }

                if (s.FaceFound && s.GazeX.HasValue)
                {
                    double norm = Math.Clamp(s.GazeX.Value / 40.0, -1.0, 1.0);
                    double gy = gazeMidY - (norm * ((VisionSignalTrackHeight * 0.5) - 2.0));
                    var pt = new Point(TimeToX(s.TimeSec), gy);
                    if (prevGaze.HasValue && (pt.X - prevGaze.Value.X) <= (trackWidth * 0.12))
                    {
                        dc.DrawLine(gazePen, prevGaze.Value, pt);
                    }

                    prevGaze = pt;
                }
                else
                {
                    prevGaze = null;
                }
            }

            dc.Pop();
            y += VisionSignalTrackHeight + LaneGap;

            // Track C: Head Motion (angular delta)
            DrawLaneLabel(dc, "Head Motion", y, VisionSignalTrackHeight, UiTypeface, GetBrush("#F0A8C8"), dpi);
            var motionBg = new Rect(LabelColumnWidth, y, trackWidth, VisionSignalTrackHeight);
            dc.DrawRectangle(GetBrush("#19131C"), null, motionBg);
            dc.PushClip(new RectangleGeometry(motionBg));
            Pen motionPen = new(GetBrush("#B5179E", 0.9), 1.5);
            motionPen.Freeze();
            for (int i = firstVIdx; i < vSamples.Count; i++)
            {
                VisionSample s = vSamples[i];
                if (s.TimeSec > viewEnd + 0.5)
                {
                    break;
                }

                if (s.FaceFound && s.HeadMotionDeg.HasValue && s.HeadMotionDeg.Value > 0.1)
                {
                    double norm = Math.Clamp(s.HeadMotionDeg.Value / 12.0, 0.0, 1.0);
                    double barH = Math.Max(1.5, norm * (VisionSignalTrackHeight - 3.0));
                    double mx = TimeToX(s.TimeSec);
                    dc.DrawLine(motionPen, new Point(mx, y + VisionSignalTrackHeight - 1.5), new Point(mx, y + VisionSignalTrackHeight - 1.5 - barH));
                }
            }

            dc.Pop();
            y += VisionSignalTrackHeight + LaneGap;
        }

        // 5. Cue lanes with short-text chips collapsing to colour bars when narrow
        Dictionary<string, Cue> cueMap = Cues?.ToDictionary(c => c.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, Cue>(StringComparer.Ordinal);

        IReadOnlyList<TimelineLane> lanes = Lanes ?? [];
        Brush chipTextBrush = GetBrush("#0E1015");
        Pen selectedPen = new(Brushes.White, 1.6);
        selectedPen.Freeze();

        foreach (TimelineLane lane in lanes)
        {
            DrawLaneLabel(dc, lane.Name, y, CueLaneHeight, UiTypeface, GetBrush("#D4D8E2"), dpi);
            dc.DrawRectangle(GetBrush("#1C2028"), null, new Rect(LabelColumnWidth, y, trackWidth, CueLaneHeight));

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
                if (x2 - x1 < 4.5)
                {
                    x2 = Math.Min(LabelColumnWidth + trackWidth, x1 + 4.5);
                }

                double opacity = cue.Severity switch
                {
                    Severity.High => 1.0,
                    Severity.Medium => 0.78,
                    _ => 0.55,
                };

                double chipW = x2 - x1;
                var rect = new Rect(x1, y + 2, chipW, CueLaneHeight - 4);
                Brush fill = GetBrush(lane.ColorHex, opacity);
                Pen? border = SelectedCue is not null && string.Equals(SelectedCue.Id, cue.Id, StringComparison.Ordinal)
                    ? selectedPen
                    : null;

                dc.DrawRoundedRectangle(fill, border, rect, 3.0, 3.0);

                // Draw short chip text when wide enough; collapses to a colour bar when narrower
                if (chipW >= 38.0)
                {
                    string chipLabel = BuildCueChipText(cue);
                    var ft = new FormattedText(
                        chipLabel,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        BoldTypeface,
                        9.5,
                        chipTextBrush,
                        dpi)
                    {
                        MaxTextWidth = Math.Max(6.0, chipW - 6.0),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis,
                    };
                    dc.DrawText(ft, new Point(x1 + 3, y + ((CueLaneHeight - ft.Height) * 0.5)));
                }

                _hitRects.Add((rect, cue));
            }

            y += CueLaneHeight + LaneGap;
        }

        // 6. Synced Playhead
        if (PositionSec >= viewStart && PositionSec <= viewEnd && DurationSec > 0)
        {
            double px = TimeToX(PositionSec);
            var playheadPen = new Pen(Brushes.White, 1.5);
            playheadPen.Freeze();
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

        if (_subjectLaneRect.Contains(pos))
        {
            _isDraggingSubjectRange = true;
            _dragIsMark = !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            _dragStartX = pos.X;
            _dragStartSec = XToTime(pos.X);
            _dragCurrentSec = _dragStartSec;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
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

        SeekRequested?.Invoke(XToTime(pos.X));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDraggingSubjectRange)
        {
            FinishSubjectRangeDrag(e.GetPosition(this), allowClickSeek: true);
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Point pos = e.GetPosition(this);
        if (DurationSec > 0 && _subjectLaneRect.Contains(pos))
        {
            _isDraggingSubjectRange = true;
            _dragIsMark = false;
            _dragStartX = pos.X;
            _dragStartSec = XToTime(pos.X);
            _dragCurrentSec = _dragStartSec;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_isDraggingSubjectRange)
        {
            FinishSubjectRangeDrag(e.GetPosition(this), allowClickSeek: false);
            e.Handled = true;
            return;
        }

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

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isDraggingSubjectRange)
        {
            _isDraggingSubjectRange = false;
            InvalidateVisual();
        }
    }

    private void FinishSubjectRangeDrag(Point endPos, bool allowClickSeek)
    {
        bool isMark = _dragIsMark;
        double startX = _dragStartX;
        double startSec = _dragStartSec;
        double endSec = XToTime(endPos.X);
        _isDraggingSubjectRange = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        InvalidateVisual();

        if (Math.Abs(endPos.X - startX) < MinSubjectDragPx)
        {
            if (allowClickSeek)
            {
                SeekRequested?.Invoke(startSec);
            }

            return;
        }

        double rangeStart = Math.Round(Math.Min(startSec, endSec), 3);
        double rangeEnd = Math.Round(Math.Max(startSec, endSec), 3);
        if (rangeEnd - rangeStart >= MinSubjectRangeSec)
        {
            SubjectRangeDragCompleted?.Invoke(isMark, rangeStart, rangeEnd);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pos = e.GetPosition(this);

        if (_isDraggingSubjectRange)
        {
            _dragCurrentSec = XToTime(pos.X);
            double s = Math.Min(_dragStartSec, _dragCurrentSec);
            double end = Math.Max(_dragStartSec, _dragCurrentSec);
            string action = _dragIsMark ? "Mark subject" : "Unmark subject";
            _hoverTip.Content = FormattableString.Invariant(
                $"{action}: [{SecondsToTimestampConverter.Format(s)}–{SecondsToTimestampConverter.Format(end)}] ({end - s:0.0} s)");
            _hoverTip.Visibility = Visibility.Visible;
            _hoverTip.IsOpen = true;
            Cursor = Cursors.SizeWE;
            InvalidateVisual();
            return;
        }

        if (DurationSec > 0 && _subjectLaneRect.Contains(pos))
        {
            _hoverTip.Content = "Subject lane: drag to mark manual subject range · Alt+drag or right-drag to unmark";
            _hoverTip.Visibility = Visibility.Visible;
            _hoverTip.IsOpen = true;
            Cursor = Cursors.Cross;
            return;
        }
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

        bool isShiftDown = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ||
                           Keyboard.IsKeyDown(Key.LeftShift) ||
                           Keyboard.IsKeyDown(Key.RightShift);
        if (isShiftDown)
        {
            HandlePanWheel(e.Delta, invertDirection: true);
            e.Handled = true;
            return;
        }

        double factor = e.Delta > 0 ? 1.3 : (1.0 / 1.3);
        Point pos = e.GetPosition(this);
        double trackWidth = Math.Max(1.0, ActualWidth - LabelColumnWidth - 8.0);
        double frac = Math.Clamp((pos.X - LabelColumnWidth) / trackWidth, 0.0, 1.0);
        HandleZoomWheel(factor, frac);
        e.Handled = true;
    }

    private void HandlePanWheel(int wheelDelta, bool invertDirection)
    {
        if (DurationSec <= 0 || wheelDelta == 0)
        {
            return;
        }

        if (PanRequested is not null)
        {
            PanRequested.Invoke(wheelDelta, invertDirection);
            return;
        }

        double maxZ = MaxZoom;
        double clampedZoom = Math.Clamp(Zoom, 1.0, maxZ);
        if (clampedZoom <= 1.01)
        {
            return;
        }

        double visible = DurationSec / clampedZoom;
        double notches = wheelDelta / 120.0;
        double signedNotches = invertDirection ? -notches : notches;
        ViewStartSec = Math.Clamp(ViewStartSec + (signedNotches * 0.15 * visible), 0.0, Math.Max(0.0, DurationSec - visible));
    }

    private void HandleZoomWheel(double factor, double anchorFraction)
    {
        if (DurationSec <= 0)
        {
            return;
        }

        if (ZoomAtAnchorRequested is not null)
        {
            ZoomAtAnchorRequested.Invoke(factor, anchorFraction);
            return;
        }

        double maxZ = MaxZoom;
        double oldZoom = Math.Clamp(Zoom, 1.0, maxZ);
        double newZoom = Math.Clamp(oldZoom * factor, 1.0, maxZ);
        double oldVisible = DurationSec / oldZoom;
        double anchorTime = Math.Clamp(ViewStartSec + (anchorFraction * oldVisible), 0.0, DurationSec);
        double newVisible = DurationSec / newZoom;

        Zoom = newZoom;
        ViewStartSec = Math.Clamp(anchorTime - (anchorFraction * newVisible), 0.0, Math.Max(0.0, DurationSec - newVisible));
    }

    private List<string> GetOrderedSpeakerIds()
    {
        if (Speakers is { Count: > 0 })
        {
            return Speakers.Select(s => s.Id).ToList();
        }

        if (SpeakerTurns is { Count: > 0 })
        {
            return SpeakerTurns.Select(t => t.Speaker).Distinct(StringComparer.Ordinal).ToList();
        }

        if (Segments is { Count: > 0 })
        {
            return ["S1"];
        }

        return [];
    }

    private IReadOnlyList<TimeRange> GetOverlaps()
    {
        if (ReferenceEquals(_cachedOverlapSource, SpeakerTurns))
        {
            return _cachedOverlaps;
        }

        _cachedOverlapSource = SpeakerTurns;
        _cachedOverlaps = SpeakerTurns is { Count: > 1 }
            ? InterruptionCounter.ComputeOverlapIntervals(SpeakerTurns)
            : [];
        return _cachedOverlaps;
    }

    private BitmapImage? GetCachedTileBitmap(string path)
    {
        if (_tileCache.TryGetValue(path, out BitmapImage? cached))
        {
            return cached;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(Path.GetFullPath(path));
            bmp.EndInit();
            bmp.Freeze();

            if (_tileCache.Count >= MaxCachedTiles && _tileCacheOrder.TryDequeue(out string? oldest))
            {
                _tileCache.Remove(oldest);
            }

            _tileCache[path] = bmp;
            _tileCacheOrder.Enqueue(path);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildCueChipText(Cue cue)
    {
        IReadOnlyDictionary<string, double>? m = cue.Evidence.FirstOrDefault()?.Metrics;
        return cue.Category switch
        {
            CueCategory.Pause => m is not null && m.TryGetValue("pauseSec", out double ps)
                ? FormattableString.Invariant($"PAUSE {ps:0.0} s")
                : FormattableString.Invariant($"PAUSE {cue.EndSec - cue.StartSec:0.0} s"),
            CueCategory.ResponseLatency => m is not null && m.TryGetValue("latencySec", out double ls)
                ? FormattableString.Invariant($"WAIT {ls:0.0} s")
                : FormattableString.Invariant($"WAIT {cue.EndSec - cue.StartSec:0.0} s"),
            CueCategory.Filler => m is not null && m.TryGetValue("count", out double cnt)
                ? FormattableString.Invariant($"FILLER ×{(int)Math.Round(cnt)}")
                : "FILLER",
            CueCategory.VocalPitch => m is not null && m.TryGetValue("robustZ", out double pz)
                ? (pz >= 0 ? "PITCH ↑" : "PITCH ↓")
                : "PITCH",
            CueCategory.VocalEnergy => m is not null && m.TryGetValue("robustZ", out double ez)
                ? (ez >= 0 ? "LEVEL ↑" : "LEVEL ↓")
                : "LEVEL",
            CueCategory.SpeechRate => m is not null && m.TryGetValue("observed", out double r)
                ? FormattableString.Invariant($"RATE {r:0.0}")
                : "RATE",
            CueCategory.Hedging => "HEDGING",
            CueCategory.Evasive => "EVASIVE",
            CueCategory.Deflection => "DEFLECT",
            CueCategory.PronounShift => "PRONOUN",
            CueCategory.TenseShift => "TENSE",
            CueCategory.Contradiction => "CONTRADICT",
            _ => cue.Category.ToString().ToUpperInvariant(),
        };
    }

    private double XToTime(double x)
    {
        double trackWidth = Math.Max(1.0, ActualWidth - LabelColumnWidth - 8.0);
        double duration = Math.Max(1.0, DurationSec);
        double zoom = Math.Clamp(Zoom, 1.0, MaxZoom);
        double visibleDur = duration / zoom;
        double viewStart = Math.Clamp(ViewStartSec, 0.0, Math.Max(0.0, duration - visibleDur));
        double frac = Math.Clamp((x - LabelColumnWidth) / trackWidth, 0.0, 1.0);
        return Math.Clamp(viewStart + (frac * visibleDur), 0.0, duration);
    }

    private static int FindFirstSegmentIndex(IReadOnlyList<TranscriptSegment> segments, double viewStart)
    {
        int lo = 0;
        int hi = segments.Count - 1;
        int ans = segments.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (segments[mid].EndSec >= viewStart)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return ans;
    }

    private static int FindFirstWindowIndex(IReadOnlyList<AcousticFrameSummary> windows, double viewStart)
    {
        int lo = 0;
        int hi = windows.Count - 1;
        int ans = windows.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (windows[mid].EndSec >= viewStart)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return ans;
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
            10.5,
            brush,
            dpi)
        {
            MaxTextWidth = LabelColumnWidth - 12.0,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(ft, new Point(6, y + ((laneHeight - ft.Height) * 0.5)));
    }

    private static int FindFirstVisionSampleIndex(IReadOnlyList<VisionSample> samples, double timeSec)
    {
        int lo = 0;
        int hi = samples.Count - 1;
        int res = samples.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (samples[mid].TimeSec >= timeSec)
            {
                res = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return Math.Max(0, res - 1);
    }

    private static double ChooseTickStep(double visibleDur)
    {
        double[] steps = [0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        foreach (double s in steps)
        {
            if (visibleDur / s <= 12.0)
            {
                return s;
            }
        }

        return 600.0;
    }

    private string FormatShortSpeakerLabel(string speakerId, bool isSubject)
    {
        string baseLabel = SpeakerLabels is not null &&
                           SpeakerLabels.TryGetValue(speakerId, out string? label) &&
                           !string.IsNullOrWhiteSpace(label)
            ? label.Trim()
            : speakerId;
        return isSubject ? $"★ {baseLabel}" : baseLabel;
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
            GetBrush("#F9C74F", 0.22),
            null,
            new RectangleGeometry(new Rect(0, 0, 8, 8))));

        var hatchPen = new Pen(GetBrush("#F9C74F", 0.9), 1.4);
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

    private static SolidColorBrush GetBrush(string hex, double opacity = 1.0)
    {
        string key = FormattableString.Invariant($"{hex}|{opacity:0.00}");
        if (BrushCache.TryGetValue(key, out SolidColorBrush? cached))
        {
            return cached;
        }

        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color) { Opacity = opacity };
        brush.Freeze();
        BrushCache[key] = brush;
        return brush;
    }
}
