using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.Acoustics;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed partial class TimelineViewModel : ObservableObject
{
    public const double MinVisibleWindowSec = 5.0;
    public const double WheelDeltaStep = 120.0;
    public const double PanFractionPerNotch = 0.15;

    [ObservableProperty] private double _durationSec;
    [ObservableProperty] private double _positionSec;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private double _viewStartSec;
    [ObservableProperty] private bool _followPlayhead = true;
    [ObservableProperty] private string _panHint = string.Empty;
    [ObservableProperty] private IReadOnlyList<TimelineLane> _lanes = [];
    [ObservableProperty] private IReadOnlyList<Cue> _cues = [];
    [ObservableProperty] private IReadOnlyList<SpeakerInfo> _speakers = [];
    [ObservableProperty] private string? _subjectSpeaker;
    [ObservableProperty] private IReadOnlyList<SpeakerTurn> _speakerTurns = [];
    [ObservableProperty] private IReadOnlyList<TranscriptSegment> _segments = [];
    [ObservableProperty] private IReadOnlyList<AcousticFrameSummary> _acousticWindows = [];
    [ObservableProperty] private IReadOnlyList<VisionSample> _visionSamples = [];
    [ObservableProperty] private bool _showVisionTracks;
    [ObservableProperty] private WaveformData? _waveform;
    [ObservableProperty] private IReadOnlyList<SpectrogramTileInfo> _spectrogramTiles = [];
    [ObservableProperty] private IReadOnlyDictionary<string, string> _speakerColors = new Dictionary<string, string>();
    [ObservableProperty] private IReadOnlyDictionary<string, string?> _speakerLabels = new Dictionary<string, string?>();
    [ObservableProperty] private Cue? _selectedCue;
    [ObservableProperty] private IReadOnlyList<TimeRange> _subjectRanges = [];
    [ObservableProperty] private bool _canUndoSubjectRange;

    public bool HasSubjectRanges => SubjectRanges.Count > 0;

    partial void OnSubjectRangesChanged(IReadOnlyList<TimeRange> value)
    {
        OnPropertyChanged(nameof(HasSubjectRanges));
    }

    public double MaxZoom => DurationSec > MinVisibleWindowSec
        ? Math.Max(1.0, DurationSec / MinVisibleWindowSec)
        : 1.0;

    public bool IsZoomedIn => DurationSec > 0 && Zoom > 1.01;

    public string VisibleWindowText
    {
        get
        {
            if (DurationSec <= 0)
            {
                return "Full";
            }

            double vis = DurationSec / Math.Clamp(Zoom, 1.0, MaxZoom);
            return vis >= DurationSec - 0.1
                ? "Full"
                : FormattableString.Invariant($"{vis:0.0} s window");
        }
    }

    partial void OnZoomChanged(double value)
    {
        OnPropertyChanged(nameof(IsZoomedIn));
        OnPropertyChanged(nameof(VisibleWindowText));
        if (value > 1.01 && !string.IsNullOrEmpty(PanHint))
        {
            PanHint = string.Empty;
        }
    }

    partial void OnDurationSecChanged(double value)
    {
        OnPropertyChanged(nameof(MaxZoom));
        OnPropertyChanged(nameof(IsZoomedIn));
        OnPropertyChanged(nameof(VisibleWindowText));
    }

    partial void OnFollowPlayheadChanged(bool value)
    {
        if (value)
        {
            EnsurePositionInView(PositionSec);
        }
    }

    partial void OnPositionSecChanged(double value)
    {
        // Auto-page the timeline when playing and zoomed in so the playhead stays in view,
        // unless suspended by a manual pan/zoom.
        if (!FollowPlayhead)
        {
            return;
        }

        EnsurePositionInView(value);
    }

    public bool PanByWheel(int wheelDelta, bool invertDirection = false)
    {
        if (wheelDelta == 0)
        {
            return false;
        }

        double notches = wheelDelta / WheelDeltaStep;
        double signedNotches = invertDirection ? -notches : notches;
        return PanByFraction(signedNotches * PanFractionPerNotch);
    }

    public bool PanByFraction(double visibleWindowFraction)
    {
        if (DurationSec <= 0)
        {
            return false;
        }

        double clampedZoom = Math.Clamp(Zoom, 1.0, MaxZoom);
        if (clampedZoom <= 1.01)
        {
            PanHint = "Zoom in to pan";
            return false;
        }

        double visible = DurationSec / clampedZoom;
        double maxStart = Math.Max(0.0, DurationSec - visible);
        double nextStart = Math.Clamp(ViewStartSec + (visibleWindowFraction * visible), 0.0, maxStart);

        PanHint = string.Empty;
        FollowPlayhead = false;
        ViewStartSec = nextStart;
        return true;
    }

    public void ZoomAtAnchor(double factor, double anchorFraction)
    {
        if (DurationSec <= 0 || factor <= 0)
        {
            return;
        }

        double maxZ = MaxZoom;
        double oldZoom = Math.Clamp(Zoom, 1.0, maxZ);
        double newZoom = Math.Clamp(oldZoom * factor, 1.0, maxZ);
        double oldVisible = DurationSec / oldZoom;
        double frac = Math.Clamp(anchorFraction, 0.0, 1.0);
        double anchorTime = Math.Clamp(ViewStartSec + (frac * oldVisible), 0.0, DurationSec);
        double newVisible = DurationSec / newZoom;

        if (newZoom > 1.01)
        {
            FollowPlayhead = false;
            PanHint = string.Empty;
        }

        Zoom = newZoom;
        ViewStartSec = Math.Clamp(anchorTime - (frac * newVisible), 0.0, Math.Max(0.0, DurationSec - newVisible));
    }

    public void ResumeFollowPlayhead()
    {
        bool wasFollowing = FollowPlayhead;
        FollowPlayhead = true;
        if (wasFollowing)
        {
            EnsurePositionInView(PositionSec);
        }
    }

    private void EnsurePositionInView(double positionSec)
    {
        if (DurationSec <= 0 || Zoom <= 1.01)
        {
            return;
        }

        double vis = DurationSec / Math.Clamp(Zoom, 1.0, MaxZoom);
        if (positionSec < ViewStartSec || positionSec > ViewStartSec + vis)
        {
            ViewStartSec = Math.Clamp(positionSec - (vis * 0.2), 0.0, Math.Max(0.0, DurationSec - vis));
        }
    }

    [RelayCommand]
    public void ZoomIn()
    {
        SetZoomCentered(Math.Min(MaxZoom, Zoom * 1.5));
    }

    [RelayCommand]
    public void ZoomOut()
    {
        SetZoomCentered(Math.Max(1.0, Zoom / 1.5));
    }

    [RelayCommand]
    public void ZoomFit()
    {
        Zoom = 1.0;
        ViewStartSec = 0.0;
        PanHint = string.Empty;
    }

    [RelayCommand]
    public void ZoomFiveSeconds()
    {
        SetZoomCentered(MaxZoom);
    }

    private void SetZoomCentered(double newZoom)
    {
        if (DurationSec <= 0)
        {
            return;
        }

        double clamped = Math.Clamp(newZoom, 1.0, MaxZoom);
        double newVis = DurationSec / clamped;
        if (clamped > 1.01)
        {
            FollowPlayhead = false;
            PanHint = string.Empty;
        }

        Zoom = clamped;
        ViewStartSec = Math.Clamp(PositionSec - (newVis * 0.5), 0.0, Math.Max(0.0, DurationSec - newVis));
    }

    public void LoadFromReport(
        AnalysisReport report,
        IReadOnlyDictionary<string, string> speakerColors,
        WaveformData? waveform = null,
        IReadOnlyList<SpectrogramTileInfo>? spectrogramTiles = null)
    {
        DurationSec = report.Probe.DurationSec;
        PositionSec = 0.0;
        Zoom = 1.0;
        ViewStartSec = 0.0;
        FollowPlayhead = true;
        PanHint = string.Empty;
        Lanes = report.Lanes;
        Cues = report.Cues;
        Speakers = report.Diarization?.Speakers ?? [];
        SubjectSpeaker = report.Diarization is { Enabled: true } ? report.Diarization.SubjectSpeaker : null;
        SpeakerTurns = report.Diarization?.Turns ?? [];
        Segments = report.Transcript.Segments;
        AcousticWindows = report.Acoustics.Windows;
        bool showVision = report.Vision is { FaceCoverage: >= 0.5, Samples.Count: > 0 };
        ShowVisionTracks = showVision;
        VisionSamples = showVision ? report.Vision!.Samples : [];
        Waveform = waveform;
        SpectrogramTiles = spectrogramTiles ?? [];
        SpeakerColors = speakerColors;
        SpeakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        SelectedCue = report.Cues.Count > 0 ? report.Cues[0] : null;
        SubjectRanges = report.Settings.SubjectRanges ?? [];
    }

    public void SetAudioVisuals(WaveformData? waveform, IReadOnlyList<SpectrogramTileInfo> spectrogramTiles)
    {
        Waveform = waveform;
        SpectrogramTiles = spectrogramTiles;
    }

    public void UpdateSpeakerLabels(IReadOnlyDictionary<string, string?> labels)
    {
        SpeakerLabels = new Dictionary<string, string?>(labels, StringComparer.Ordinal);
    }
}
