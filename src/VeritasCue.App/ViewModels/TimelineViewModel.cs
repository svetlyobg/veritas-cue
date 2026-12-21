using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.Acoustics;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed partial class TimelineViewModel : ObservableObject
{
    public const double MinVisibleWindowSec = 5.0;

    [ObservableProperty] private double _durationSec;
    [ObservableProperty] private double _positionSec;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private double _viewStartSec;
    [ObservableProperty] private IReadOnlyList<TimelineLane> _lanes = [];
    [ObservableProperty] private IReadOnlyList<Cue> _cues = [];
    [ObservableProperty] private IReadOnlyList<SpeakerInfo> _speakers = [];
    [ObservableProperty] private string? _subjectSpeaker;
    [ObservableProperty] private IReadOnlyList<SpeakerTurn> _speakerTurns = [];
    [ObservableProperty] private IReadOnlyList<TranscriptSegment> _segments = [];
    [ObservableProperty] private IReadOnlyList<AcousticFrameSummary> _acousticWindows = [];
    [ObservableProperty] private WaveformData? _waveform;
    [ObservableProperty] private IReadOnlyList<SpectrogramTileInfo> _spectrogramTiles = [];
    [ObservableProperty] private IReadOnlyDictionary<string, string> _speakerColors = new Dictionary<string, string>();
    [ObservableProperty] private IReadOnlyDictionary<string, string?> _speakerLabels = new Dictionary<string, string?>();
    [ObservableProperty] private Cue? _selectedCue;

    public double MaxZoom => DurationSec > MinVisibleWindowSec
        ? Math.Max(1.0, DurationSec / MinVisibleWindowSec)
        : 1.0;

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
        OnPropertyChanged(nameof(VisibleWindowText));
    }

    partial void OnDurationSecChanged(double value)
    {
        OnPropertyChanged(nameof(MaxZoom));
        OnPropertyChanged(nameof(VisibleWindowText));
    }

    partial void OnPositionSecChanged(double value)
    {
        // Auto-page the timeline when playing and zoomed in so the playhead stays in view.
        if (DurationSec <= 0 || Zoom <= 1.01)
        {
            return;
        }

        double vis = DurationSec / Math.Clamp(Zoom, 1.0, MaxZoom);
        if (value < ViewStartSec || value > ViewStartSec + vis)
        {
            ViewStartSec = Math.Clamp(value - (vis * 0.2), 0.0, Math.Max(0.0, DurationSec - vis));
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
        Lanes = report.Lanes;
        Cues = report.Cues;
        Speakers = report.Diarization?.Speakers ?? [];
        SubjectSpeaker = report.Diarization is { Enabled: true } ? report.Diarization.SubjectSpeaker : null;
        SpeakerTurns = report.Diarization?.Turns ?? [];
        Segments = report.Transcript.Segments;
        AcousticWindows = report.Acoustics.Windows;
        Waveform = waveform;
        SpectrogramTiles = spectrogramTiles ?? [];
        SpeakerColors = speakerColors;
        SpeakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        SelectedCue = report.Cues.Count > 0 ? report.Cues[0] : null;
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
