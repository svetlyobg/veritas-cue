using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using VeritasCue.App.Converters;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed record CueBadgeItem(Cue Cue, string Label, string ColorHex);

public sealed record TranscriptRowItem(
    string SegmentId,
    double StartSec,
    double EndSec,
    string StartText,
    string EndText,
    string SpeakerDisplay,
    string SpeakerColorHex,
    bool IsSubject,
    string Language,
    string Text,
    IReadOnlyList<CueBadgeItem> Badges);

public sealed partial class TranscriptViewModel : ObservableObject
{
    private List<TranscriptRowItem> _allRows = [];
    private long _lastUserScrollTick;

    public ObservableCollection<TranscriptRowItem> Rows { get; } = [];

    public IReadOnlyList<string> FilterOptions { get; } =
    [
        "All segments",
        "With any cue",
        "VocalPitch",
        "VocalEnergy",
        "Pause",
        "ResponseLatency",
        "SpeechRate",
        "Hedging",
        "Evasive",
        "Deflection",
        "PronounShift",
        "TenseShift",
        "Contradiction",
    ];

    [ObservableProperty]
    private string _selectedFilter = "All segments";

    [ObservableProperty]
    private TranscriptRowItem? _selectedRow;

    [ObservableProperty]
    private TranscriptRowItem? _currentRow;

    public bool ShouldAutoScroll => (Environment.TickCount64 - _lastUserScrollTick) > 3000;

    public void NotifyUserScrolled()
    {
        _lastUserScrollTick = Environment.TickCount64;
    }

    public void LoadFromReport(AnalysisReport report, IReadOnlyDictionary<string, string> speakerColors)
    {
        string? subject = report.Diarization is { Enabled: true } ? report.Diarization.SubjectSpeaker : null;
        Dictionary<string, string?> labels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        var cuesBySeg = new Dictionary<string, List<Cue>>(StringComparer.Ordinal);
        foreach (Cue cue in report.Cues)
        {
            foreach (string segId in cue.Evidence.Select(e => e.SegmentId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)!)
            {
                if (!cuesBySeg.TryGetValue(segId!, out List<Cue>? list))
                {
                    list = [];
                    cuesBySeg[segId!] = list;
                }

                list.Add(cue);
            }
        }

        _allRows = new List<TranscriptRowItem>(report.Transcript.Segments.Count);
        foreach (TranscriptSegment seg in report.Transcript.Segments)
        {
            bool isSubject = !string.IsNullOrWhiteSpace(subject) &&
                             string.Equals(seg.Speaker, subject, StringComparison.Ordinal);

            string spkDisplay = seg.Speaker ?? "—";
            if (seg.Speaker is not null && labels.TryGetValue(seg.Speaker, out string? custom) && !string.IsNullOrWhiteSpace(custom))
            {
                spkDisplay = $"{seg.Speaker} ({custom})";
            }

            if (isSubject)
            {
                spkDisplay += " ★";
            }

            string colorHex = seg.Speaker is not null && speakerColors.TryGetValue(seg.Speaker, out string? hex)
                ? hex
                : "#4A5568";

            List<CueBadgeItem> badges = cuesBySeg.TryGetValue(seg.Id, out List<Cue>? segCues)
                ? segCues.Select(c => new CueBadgeItem(c, c.Category.ToString(), CueCategoryToBrushConverter.GetHex(c.Category))).ToList()
                : [];

            _allRows.Add(new TranscriptRowItem(
                SegmentId: seg.Id,
                StartSec: seg.StartSec,
                EndSec: seg.EndSec,
                StartText: SecondsToTimestampConverter.Format(seg.StartSec),
                EndText: SecondsToTimestampConverter.Format(seg.EndSec),
                SpeakerDisplay: spkDisplay,
                SpeakerColorHex: colorHex,
                IsSubject: isSubject,
                Language: seg.Language.ToString().ToLowerInvariant(),
                Text: seg.Overlap ? $"[overlap] {seg.Text}" : seg.Text,
                Badges: badges));
        }

        ApplyFilter();
    }

    partial void OnSelectedFilterChanged(string value)
    {
        ApplyFilter();
    }

    public void UpdateCurrentTime(double positionSec)
    {
        if (Rows.Count == 0)
        {
            return;
        }

        // Binary search by StartSec (SPEC §3.5)
        int lo = 0;
        int hi = Rows.Count - 1;
        int best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (Rows[mid].StartSec <= positionSec)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (best >= 0 && CurrentRow != Rows[best])
        {
            CurrentRow = Rows[best];
        }
    }

    private void ApplyFilter()
    {
        Rows.Clear();
        foreach (TranscriptRowItem row in _allRows)
        {
            bool include = SelectedFilter switch
            {
                "All segments" => true,
                "With any cue" => row.Badges.Count > 0,
                _ => row.Badges.Any(b => string.Equals(b.Label, SelectedFilter, StringComparison.OrdinalIgnoreCase)),
            };

            if (include)
            {
                Rows.Add(row);
            }
        }
    }
}
