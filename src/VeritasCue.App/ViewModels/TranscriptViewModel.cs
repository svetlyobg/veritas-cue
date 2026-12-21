using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.App.Converters;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed record CueBadgeItem(Cue Cue, string Label, string ColorHex);

public sealed partial class SpeakerFilterItem : ObservableObject
{
    public string? SpeakerId { get; }
    public string ColorHex { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    private bool _isSelected = true;

    public SpeakerFilterItem(string? speakerId, string displayName, string colorHex)
    {
        SpeakerId = speakerId;
        _displayName = displayName;
        ColorHex = colorHex;
    }
}

public sealed record TranscriptRowItem(
    string SegmentId,
    double StartSec,
    double EndSec,
    string StartText,
    string EndText,
    string? SpeakerId,
    string SpeakerDisplay,
    string SpeakerColorHex,
    bool IsSubject,
    bool IsOverlap,
    string Language,
    string Text,
    IReadOnlyList<CueBadgeItem> Badges,
    TranscriptSegment Segment);

public sealed partial class TranscriptViewModel : ObservableObject
{
    private const string UnassignedDisplay = "(unassigned)";

    private List<TranscriptRowItem> _allRows = [];
    private long _lastUserScrollTick;

    public ObservableCollection<TranscriptRowItem> Rows { get; } = [];
    public ObservableCollection<SpeakerFilterItem> SpeakerFilters { get; } = [];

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
        "Filler",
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
            foreach (string segId in cue.Evidence
                         .Select(e => e.SegmentId)
                         .Where(id => !string.IsNullOrWhiteSpace(id))
                         .Distinct(StringComparer.Ordinal)!)
            {
                if (!cuesBySeg.TryGetValue(segId!, out List<Cue>? list))
                {
                    list = [];
                    cuesBySeg[segId!] = list;
                }

                list.Add(cue);
            }
        }

        // Preserve any previously deselected speakers by ID when reloading after an edit
        var previousSelection = SpeakerFilters.ToDictionary(
            f => f.SpeakerId ?? string.Empty,
            f => f.IsSelected,
            StringComparer.Ordinal);

        foreach (SpeakerFilterItem existing in SpeakerFilters)
        {
            existing.PropertyChanged -= OnSpeakerFilterItemChanged;
        }
        SpeakerFilters.Clear();

        var seenSpeakers = new HashSet<string>(StringComparer.Ordinal);
        bool hasUnassigned = false;

        if (report.Diarization is { Enabled: true })
        {
            foreach (SpeakerInfo spk in report.Diarization.Speakers)
            {
                if (seenSpeakers.Add(spk.Id))
                {
                    string hex = speakerColors.TryGetValue(spk.Id, out string? c) ? c : "#5C7CFA";
                    var item = new SpeakerFilterItem(spk.Id, FormatFilterName(spk.Id, spk.Label), hex)
                    {
                        IsSelected = !previousSelection.TryGetValue(spk.Id, out bool prev) || prev,
                    };
                    item.PropertyChanged += OnSpeakerFilterItemChanged;
                    SpeakerFilters.Add(item);
                }
            }
        }

        _allRows = new List<TranscriptRowItem>(report.Transcript.Segments.Count);
        foreach (TranscriptSegment seg in report.Transcript.Segments)
        {
            if (string.IsNullOrWhiteSpace(seg.Speaker))
            {
                hasUnassigned = true;
            }

            bool isSubject = !string.IsNullOrWhiteSpace(subject) &&
                             string.Equals(seg.Speaker, subject, StringComparison.Ordinal);

            string spkDisplay = FormatRowSpeaker(seg.Speaker, labels, isSubject);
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
                SpeakerId: seg.Speaker,
                SpeakerDisplay: spkDisplay,
                SpeakerColorHex: colorHex,
                IsSubject: isSubject,
                IsOverlap: seg.Overlap,
                Language: seg.Language.ToString().ToLowerInvariant(),
                Text: seg.Text,
                Badges: badges,
                Segment: seg));
        }

        if (hasUnassigned && report.Diarization is { Enabled: true })
        {
            var unassignedItem = new SpeakerFilterItem(null, UnassignedDisplay, "#4A5568")
            {
                IsSelected = !previousSelection.TryGetValue(string.Empty, out bool prev) || prev,
            };
            unassignedItem.PropertyChanged += OnSpeakerFilterItemChanged;
            SpeakerFilters.Add(unassignedItem);
        }

        ApplyFilter();
    }

    public void RefreshSpeakerLabels(IReadOnlyDictionary<string, string?> labels, string? subjectSpeaker)
    {
        foreach (SpeakerFilterItem f in SpeakerFilters)
        {
            if (f.SpeakerId is not null)
            {
                labels.TryGetValue(f.SpeakerId, out string? lbl);
                f.DisplayName = FormatFilterName(f.SpeakerId, lbl);
            }
        }

        for (int i = 0; i < _allRows.Count; i++)
        {
            TranscriptRowItem row = _allRows[i];
            bool isSubject = !string.IsNullOrWhiteSpace(subjectSpeaker) &&
                             string.Equals(row.SpeakerId, subjectSpeaker, StringComparison.Ordinal);
            string display = FormatRowSpeaker(row.SpeakerId, labels, isSubject);
            if (!string.Equals(row.SpeakerDisplay, display, StringComparison.Ordinal))
            {
                _allRows[i] = row with { SpeakerDisplay = display, IsSubject = isSubject };
            }
        }

        ApplyFilter();
    }

    public IReadOnlyList<TranscriptSegment> GetFilteredSegments()
    {
        return Rows.Select(r => r.Segment).ToList();
    }

    public string GetActiveFilterSummary()
    {
        string speakerPart;
        if (SpeakerFilters.Count == 0 || SpeakerFilters.All(f => f.IsSelected))
        {
            speakerPart = "Speakers: All";
        }
        else
        {
            List<string> selected = SpeakerFilters.Where(f => f.IsSelected).Select(f => f.DisplayName).ToList();
            speakerPart = selected.Count == 0
                ? "Speakers: None"
                : $"Speakers: {string.Join(", ", selected)}";
        }

        return $"{speakerPart} · Cues: {SelectedFilter}";
    }

    [RelayCommand]
    private void SelectAllSpeakers()
    {
        foreach (SpeakerFilterItem item in SpeakerFilters)
        {
            item.IsSelected = true;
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

    public IReadOnlySet<string>? GetSelectedSpeakerFilter()
    {
        if (SpeakerFilters.Count == 0 || SpeakerFilters.All(f => f.IsSelected))
        {
            return null;
        }

        return new HashSet<string>(
            SpeakerFilters.Where(f => f.IsSelected && !string.IsNullOrWhiteSpace(f.SpeakerId)).Select(f => f.SpeakerId!),
            StringComparer.Ordinal);
    }

    private void OnSpeakerFilterItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SpeakerFilterItem.IsSelected))
        {
            ApplyFilter();
        }
    }

    private void ApplyFilter()
    {
        bool filterBySpeaker = SpeakerFilters.Count > 0 && SpeakerFilters.Any(f => !f.IsSelected);
        HashSet<string>? allowedSpeakers = null;
        bool allowUnassigned = true;

        if (filterBySpeaker)
        {
            allowedSpeakers = new HashSet<string>(
                SpeakerFilters.Where(f => f.IsSelected && f.SpeakerId is not null).Select(f => f.SpeakerId!),
                StringComparer.Ordinal);
            allowUnassigned = SpeakerFilters.Any(f => f.IsSelected && f.SpeakerId is null);
        }

        Rows.Clear();
        foreach (TranscriptRowItem row in _allRows)
        {
            bool speakerMatch = !filterBySpeaker ||
                                (row.SpeakerId is null
                                    ? allowUnassigned
                                    : allowedSpeakers!.Contains(row.SpeakerId));

            if (!speakerMatch)
            {
                continue;
            }

            bool cueMatch = SelectedFilter switch
            {
                "All segments" => true,
                "With any cue" => row.Badges.Count > 0,
                _ => row.Badges.Any(b => string.Equals(b.Label, SelectedFilter, StringComparison.OrdinalIgnoreCase)),
            };

            if (cueMatch)
            {
                Rows.Add(row);
            }
        }
    }

    private static string FormatFilterName(string speakerId, string? customLabel)
    {
        return !string.IsNullOrWhiteSpace(customLabel)
            ? $"{speakerId} ({customLabel.Trim()})"
            : speakerId;
    }

    private static string FormatRowSpeaker(
        string? speakerId,
        IReadOnlyDictionary<string, string?> labels,
        bool isSubject)
    {
        if (string.IsNullOrWhiteSpace(speakerId))
        {
            return UnassignedDisplay;
        }

        string display = labels.TryGetValue(speakerId, out string? custom) && !string.IsNullOrWhiteSpace(custom)
            ? $"{speakerId} ({custom.Trim()})"
            : speakerId;

        return isSubject ? $"{display} ★" : display;
    }
}
