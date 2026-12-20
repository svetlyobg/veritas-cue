using CommunityToolkit.Mvvm.ComponentModel;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed partial class TimelineViewModel : ObservableObject
{
    [ObservableProperty]
    private double _durationSec;

    [ObservableProperty]
    private double _positionSec;

    [ObservableProperty]
    private double _zoom = 1.0;

    [ObservableProperty]
    private double _viewStartSec;

    [ObservableProperty]
    private IReadOnlyList<TimelineLane> _lanes = [];

    [ObservableProperty]
    private IReadOnlyList<Cue> _cues = [];

    [ObservableProperty]
    private IReadOnlyList<SpeakerTurn> _speakerTurns = [];

    [ObservableProperty]
    private IReadOnlyDictionary<string, string> _speakerColors = new Dictionary<string, string>();

    [ObservableProperty]
    private IReadOnlyDictionary<string, string?> _speakerLabels = new Dictionary<string, string?>();

    [ObservableProperty]
    private Cue? _selectedCue;

    public void LoadFromReport(AnalysisReport report, IReadOnlyDictionary<string, string> speakerColors)
    {
        DurationSec = report.Probe.DurationSec;
        PositionSec = 0.0;
        Zoom = 1.0;
        ViewStartSec = 0.0;
        Lanes = report.Lanes;
        Cues = report.Cues;
        SpeakerTurns = report.Diarization?.Turns ?? [];
        SpeakerColors = speakerColors;
        SpeakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);
        SelectedCue = report.Cues.Count > 0 ? report.Cues[0] : null;
    }

    public void UpdateSpeakerLabels(IReadOnlyDictionary<string, string?> labels)
    {
        SpeakerLabels = new Dictionary<string, string?>(labels, StringComparer.Ordinal);
    }
}
