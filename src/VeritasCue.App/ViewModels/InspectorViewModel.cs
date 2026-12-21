using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using VeritasCue.App.Controls;
using VeritasCue.App.Converters;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed record InspectorSpeakerOption(string Id, string DisplayName, bool IsSubject);

/// <summary>
/// Right-side Inspector panel for the selected speaker (default subject):
/// live ±10 s sparklines for pitch (Hz), level (dB), speech rate (syl/s) with dashed baseline,
/// current-turn filler and pause counters, and the playhead Response-Latency readout (SPEC §7 M7.5 items 2–3).
/// </summary>
public sealed partial class InspectorViewModel : ObservableObject
{
    public const double LatencyBarMaxSec = 8.0;

    private AnalysisReport? _report;
    private IReadOnlyList<ResponseLatencyMeasurement> _latencies = [];
    private IReadOnlyList<FillerMarker> _fillers = [];
    private IReadOnlyList<Cue> _pauseCues = [];

    public ObservableCollection<InspectorSpeakerOption> SpeakerOptions { get; } = [];

    [ObservableProperty] private InspectorSpeakerOption? _selectedSpeaker;
    [ObservableProperty] private double _positionSec;

    // Response-latency readout (M7.5 item 2)
    [ObservableProperty] private string _latencyDisplay = "—";
    [ObservableProperty] private string _latencySubtext = "No preceding response measurement";
    [ObservableProperty] private double _latencyBarFraction;
    [ObservableProperty] private double _latencyThresholdFraction = 1.0 / LatencyBarMaxSec;
    [ObservableProperty] private bool _isLatencyAboveThreshold;
    [ObservableProperty] private bool _hasLatencyMeasurement;

    // Sparkline series (±10 s around playhead)
    [ObservableProperty] private IReadOnlyList<SparklinePoint> _pitchPoints = [];
    [ObservableProperty] private IReadOnlyList<SparklinePoint> _levelPoints = [];
    [ObservableProperty] private IReadOnlyList<SparklinePoint> _ratePoints = [];

    [ObservableProperty] private double? _pitchBaseline;
    [ObservableProperty] private double? _levelBaseline;
    [ObservableProperty] private double? _rateBaseline;

    [ObservableProperty] private string _pitchReadout = "—";
    [ObservableProperty] private string _levelReadout = "—";
    [ObservableProperty] private string _rateReadout = "—";

    // Current turn counters
    [ObservableProperty] private string _currentTurnLabel = "No active turn";
    [ObservableProperty] private int _currentTurnFillers;
    [ObservableProperty] private int _currentTurnPauses;

    partial void OnSelectedSpeakerChanged(InspectorSpeakerOption? value)
    {
        RebuildSeriesForSelectedSpeaker();
        UpdateAtTime(PositionSec);
    }

    public void LoadFromReport(AnalysisReport report)
    {
        _report = report;
        _latencies = report.Acoustics.ResponseLatencies ?? [];
        _fillers = report.Acoustics.Fillers ?? [];
        _pauseCues = report.Cues.Where(c => c.Category == CueCategory.Pause).ToList();

        SpeakerOptions.Clear();
        if (report.Diarization is { Enabled: true, Speakers.Count: > 0 } diar)
        {
            foreach (SpeakerInfo sp in diar.Speakers)
            {
                bool isSub = string.Equals(sp.Id, diar.SubjectSpeaker, StringComparison.Ordinal);
                string name = string.IsNullOrWhiteSpace(sp.Label) ? sp.Id : $"{sp.Id} ({sp.Label})";
                if (isSub)
                {
                    name += " ★";
                }

                SpeakerOptions.Add(new InspectorSpeakerOption(sp.Id, name, isSub));
            }

            SelectedSpeaker = SpeakerOptions.FirstOrDefault(s => s.IsSubject) ?? SpeakerOptions.FirstOrDefault();
        }
        else
        {
            var single = new InspectorSpeakerOption("S1", "All Speech (Subject)", true);
            SpeakerOptions.Add(single);
            SelectedSpeaker = single;
        }

        RebuildSeriesForSelectedSpeaker();
        UpdateAtTime(0.0);
    }

    public void RefreshSpeakerLabels(IReadOnlyDictionary<string, string?> labels)
    {
        if (_report is null || SpeakerOptions.Count == 0)
        {
            return;
        }

        string? selectedId = SelectedSpeaker?.Id;
        for (int i = 0; i < SpeakerOptions.Count; i++)
        {
            InspectorSpeakerOption cur = SpeakerOptions[i];
            if (labels.TryGetValue(cur.Id, out string? lbl))
            {
                string name = string.IsNullOrWhiteSpace(lbl) ? cur.Id : $"{cur.Id} ({lbl})";
                if (cur.IsSubject)
                {
                    name += " ★";
                }

                SpeakerOptions[i] = cur with { DisplayName = name };
            }
        }

        if (selectedId is not null)
        {
            SelectedSpeaker = SpeakerOptions.FirstOrDefault(s => string.Equals(s.Id, selectedId, StringComparison.Ordinal));
        }
    }

    public void UpdateAtTime(double sec)
    {
        PositionSec = sec;
        if (_report is null)
        {
            return;
        }

        UpdateLatencyReadout(sec);
        UpdateLiveReadouts(sec);
        UpdateCurrentTurnCounters(sec);
    }

    private void RebuildSeriesForSelectedSpeaker()
    {
        if (_report is null)
        {
            PitchPoints = [];
            LevelPoints = [];
            RatePoints = [];
            PitchBaseline = null;
            LevelBaseline = null;
            RateBaseline = null;
            return;
        }

        IReadOnlyList<AcousticFrameSummary> windows = _report.Acoustics.Windows;
        bool filterByTurns = _report.Diarization is { Enabled: true } && SelectedSpeaker is not null;
        List<SpeakerTurn>? speakerTurns = filterByTurns
            ? _report.Diarization!.Turns
                .Where(t => string.Equals(t.Speaker, SelectedSpeaker!.Id, StringComparison.Ordinal))
                .ToList()
            : null;

        var pitch = new List<SparklinePoint>(windows.Count);
        var level = new List<SparklinePoint>(windows.Count);
        var rate = new List<SparklinePoint>(windows.Count);

        foreach (AcousticFrameSummary win in windows)
        {
            double mid = 0.5 * (win.StartSec + win.EndSec);
            bool inSpeaker = speakerTurns is null || speakerTurns.Count == 0 ||
                             speakerTurns.Any(t => mid >= t.StartSec && mid <= t.EndSec);

            pitch.Add(new SparklinePoint(mid, inSpeaker ? win.F0MedianHz : null));
            level.Add(new SparklinePoint(mid, inSpeaker ? win.RmsDb : null));
            rate.Add(new SparklinePoint(mid, inSpeaker && win.SyllablesPerSec > 0 ? win.SyllablesPerSec : null));
        }

        PitchPoints = pitch;
        LevelPoints = level;
        RatePoints = rate;

        // Dashed baseline applies to the subject speaker
        bool showSubjectBaseline = SelectedSpeaker is null || SelectedSpeaker.IsSubject;
        BaselineStats bl = _report.Acoustics.Baseline;
        PitchBaseline = showSubjectBaseline && bl.F0MedianHz > 0 ? bl.F0MedianHz : null;
        LevelBaseline = showSubjectBaseline ? bl.RmsMedianDb : null;
        RateBaseline = showSubjectBaseline && bl.SyllablesPerSecMedian > 0 ? bl.SyllablesPerSecMedian : null;
    }

    private void UpdateLatencyReadout(double sec)
    {
        ResponseLatencyMeasurement? nearest = null;
        foreach (ResponseLatencyMeasurement m in _latencies)
        {
            if (m.PromptEndSec <= sec + 0.25)
            {
                nearest = m;
            }
            else
            {
                break;
            }
        }

        if (nearest is null)
        {
            HasLatencyMeasurement = false;
            IsLatencyAboveThreshold = false;
            LatencyDisplay = "—";
            LatencySubtext = "No preceding turn transition";
            LatencyBarFraction = 0.0;
            LatencyThresholdFraction = 1.0 / LatencyBarMaxSec;
            return;
        }

        HasLatencyMeasurement = true;
        IsLatencyAboveThreshold = nearest.ExceedsThreshold;
        LatencyDisplay = FormattableString.Invariant($"{nearest.LatencySec:0.0} s");
        LatencyBarFraction = Math.Clamp(nearest.LatencySec / LatencyBarMaxSec, 0.0, 1.0);
        LatencyThresholdFraction = Math.Clamp(nearest.ThresholdSec / LatencyBarMaxSec, 0.0, 1.0);

        string qNote = nearest.IsQuestion ? "after question" : "turn gap";
        LatencySubtext = nearest.ExceedsThreshold
            ? FormattableString.Invariant($"{qNote} at {SecondsToTimestampConverter.Format(nearest.AnswerStartSec)} · threshold {nearest.ThresholdSec:0.0} s")
            : FormattableString.Invariant($"{qNote} at {SecondsToTimestampConverter.Format(nearest.AnswerStartSec)} · below threshold ({nearest.ThresholdSec:0.0} s)");
    }

    private void UpdateLiveReadouts(double sec)
    {
        double? p = SampleNearest(PitchPoints, sec);
        double? l = SampleNearest(LevelPoints, sec);
        double? r = SampleNearest(RatePoints, sec);

        PitchReadout = p.HasValue ? FormattableString.Invariant($"{p.Value:0} Hz") : "—";
        LevelReadout = l.HasValue ? FormattableString.Invariant($"{l.Value:0.0} dB") : "—";
        RateReadout = r.HasValue ? FormattableString.Invariant($"{r.Value:0.0} syl/s") : "—";
    }

    private void UpdateCurrentTurnCounters(double sec)
    {
        if (_report is null)
        {
            return;
        }

        double? turnStart = null;
        double? turnEnd = null;
        string? spkId = SelectedSpeaker?.Id;

        if (_report.Diarization is { Enabled: true } diar && spkId is not null)
        {
            SpeakerTurn? active = diar.Turns.FirstOrDefault(
                t => string.Equals(t.Speaker, spkId, StringComparison.Ordinal) &&
                     sec >= t.StartSec - 0.15 && sec <= t.EndSec + 0.15);

            // If playhead is between turns, show the most recent turn of this speaker.
            active ??= diar.Turns
                .Where(t => string.Equals(t.Speaker, spkId, StringComparison.Ordinal) && t.StartSec <= sec)
                .OrderByDescending(t => t.EndSec)
                .FirstOrDefault();

            if (active is not null)
            {
                turnStart = active.StartSec;
                turnEnd = active.EndSec;
            }
        }
        else
        {
            TranscriptSegment? seg = _report.Transcript.Segments.FirstOrDefault(s => sec >= s.StartSec && sec <= s.EndSec);
            if (seg is not null)
            {
                turnStart = seg.StartSec;
                turnEnd = seg.EndSec;
            }
        }

        if (turnStart is null || turnEnd is null)
        {
            CurrentTurnLabel = "No active turn";
            CurrentTurnFillers = 0;
            CurrentTurnPauses = 0;
            return;
        }

        double ts = turnStart.Value;
        double te = turnEnd.Value;
        CurrentTurnLabel = $"Turn {SecondsToTimestampConverter.Format(ts)}–{SecondsToTimestampConverter.Format(te)}";

        CurrentTurnFillers = _fillers.Count(f =>
            f.EndSec >= ts - 0.1 && f.StartSec <= te + 0.1 &&
            (spkId is null || f.Speaker is null || string.Equals(f.Speaker, spkId, StringComparison.Ordinal)));

        CurrentTurnPauses = _pauseCues.Count(c =>
            c.EndSec >= ts - 0.1 && c.StartSec <= te + 0.1 &&
            (spkId is null || c.Speaker is null || string.Equals(c.Speaker, spkId, StringComparison.Ordinal)));
    }

    private static double? SampleNearest(IReadOnlyList<SparklinePoint> pts, double sec)
    {
        if (pts.Count == 0)
        {
            return null;
        }

        int lo = 0;
        int hi = pts.Count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (pts[mid].TimeSec < sec)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        int idx = lo;
        if (idx > 0 && Math.Abs(pts[idx - 1].TimeSec - sec) < Math.Abs(pts[idx].TimeSec - sec))
        {
            idx--;
        }

        return Math.Abs(pts[idx].TimeSec - sec) <= 1.2 ? pts[idx].Value : null;
    }
}
