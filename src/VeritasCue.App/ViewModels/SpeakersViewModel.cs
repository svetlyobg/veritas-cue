using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed partial class SpeakerListItem : ObservableObject
{
    public string Id { get; }
    public string ColorHex { get; }
    public double TotalSpeechSec { get; }
    public double SpeechPercent { get; }
    public int TurnCount { get; }
    public int InterruptionsMade { get; }
    public double? F0MedianHz { get; }

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private bool _isSubject;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Id : $"{Id} ({Label.Trim()})";

    public SpeakerListItem(
        SpeakerInfo info,
        string colorHex,
        double speechPercent,
        int interruptionsMade,
        bool isSubject)
    {
        Id = info.Id;
        ColorHex = colorHex;
        TotalSpeechSec = info.TotalSpeechSec;
        SpeechPercent = speechPercent;
        TurnCount = info.TurnCount;
        InterruptionsMade = interruptionsMade;
        F0MedianHz = info.F0MedianHz;
        _label = info.Label ?? string.Empty;
        _isSubject = isSubject;
        UpdateSummaryText();
    }

    partial void OnLabelChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayName));
        UpdateSummaryText();
    }

    private void UpdateSummaryText()
    {
        string namePart = DisplayName;
        string turnWord = TurnCount == 1 ? "turn" : "turns";
        string interruptPart = InterruptionsMade > 0
            ? FormattableString.Invariant($" · {InterruptionsMade} {(InterruptionsMade == 1 ? "interrupt" : "interrupts")}")
            : string.Empty;
        string f0Part = F0MedianHz.HasValue
            ? FormattableString.Invariant($" · ~{F0MedianHz.Value:0} Hz")
            : string.Empty;
        SummaryText = FormattableString.Invariant(
            $"{namePart} · {SpeechPercent:0.0}% · {TurnCount} {turnWord}{interruptPart}{f0Part}");
    }
}

public sealed partial class SpeakersViewModel : ObservableObject
{
    private static readonly string[] Palette =
    [
        "#5C7CFA",
        "#38D9A9",
        "#FFA94D",
        "#E599F7",
        "#FF6B6B",
        "#66D9E8",
        "#A9E34B",
        "#FFD43B",
    ];

    private IReadOnlyList<SpeakerInterruptionPair> _interruptionPairs = [];

    public ObservableCollection<SpeakerListItem> Speakers { get; } = [];

    [ObservableProperty]
    private string _statusMessage = "No speaker diarization loaded.";

    [ObservableProperty]
    private string _interruptionsSummary = string.Empty;

    [ObservableProperty]
    private bool _canModifySpeakers;

    [ObservableProperty]
    private bool _canUndo;

    public event Func<string, Task>? SubjectChangeRequested;
    public event Func<string, string?, Task>? LabelCommitRequested;
    public event Func<string, string, Task>? MergeRequested;
    public event Func<string, Task>? DissolveRequested;
    public event Func<Task>? UndoRequested;

    public IReadOnlyDictionary<string, string> LoadFromDiarization(DiarizationResult? diarization)
    {
        Speakers.Clear();
        _interruptionPairs = [];
        InterruptionsSummary = string.Empty;
        CanModifySpeakers = false;

        var colors = new Dictionary<string, string>(StringComparer.Ordinal);

        if (diarization is null || !diarization.Enabled || diarization.Speakers.Count == 0)
        {
            StatusMessage = "Diarization disabled or single-speaker fallback.";
            return colors;
        }

        _interruptionPairs = InterruptionCounter.CountPairs(diarization.Turns);
        IReadOnlyDictionary<string, int> interruptionsMade = InterruptionCounter.CountMadeBySpeaker(diarization.Turns);

        double totalSpeech = diarization.Speakers.Sum(s => s.TotalSpeechSec);
        for (int i = 0; i < diarization.Speakers.Count; i++)
        {
            SpeakerInfo info = diarization.Speakers[i];
            string hex = Palette[i % Palette.Length];
            colors[info.Id] = hex;

            double pct = totalSpeech > 0 ? (info.TotalSpeechSec / totalSpeech) * 100.0 : 0.0;
            bool isSubject = string.Equals(info.Id, diarization.SubjectSpeaker, StringComparison.Ordinal);
            int made = interruptionsMade.GetValueOrDefault(info.Id);
            Speakers.Add(new SpeakerListItem(info, hex, pct, made, isSubject));
        }

        CanModifySpeakers = diarization.Speakers.Count >= 2;
        RefreshStatusAndInterruptions(diarization.NumSpeakers, diarization.SubjectSpeaker, diarization.OverlapSec);
        return colors;
    }

    public IReadOnlyDictionary<string, string?> GetLabelMap()
    {
        return Speakers.ToDictionary(
            s => s.Id,
            s => string.IsNullOrWhiteSpace(s.Label) ? null : s.Label.Trim(),
            StringComparer.Ordinal);
    }

    public void RefreshStatusLabels(string subjectSpeaker, double overlapSec)
    {
        RefreshStatusAndInterruptions(Speakers.Count, subjectSpeaker, overlapSec);
    }

    public async Task CommitLabelAsync(SpeakerListItem? item)
    {
        if (item is null || LabelCommitRequested is null)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(item.Label) ? null : item.Label.Trim();
        await LabelCommitRequested.Invoke(item.Id, normalized);
    }

    public async Task RequestMergeAsync(string sourceSpeakerId, string targetSpeakerId)
    {
        if (MergeRequested is not null)
        {
            await MergeRequested.Invoke(sourceSpeakerId, targetSpeakerId);
        }
    }

    [RelayCommand]
    private async Task SelectSubjectAsync(SpeakerListItem? item)
    {
        if (item is null || item.IsSubject)
        {
            return;
        }

        foreach (SpeakerListItem s in Speakers)
        {
            s.IsSubject = string.Equals(s.Id, item.Id, StringComparison.Ordinal);
        }

        if (SubjectChangeRequested is not null)
        {
            await SubjectChangeRequested.Invoke(item.Id);
        }
    }

    [RelayCommand]
    private async Task DissolveSpeakerAsync(SpeakerListItem? item)
    {
        if (item is null || Speakers.Count < 2 || DissolveRequested is null)
        {
            return;
        }

        await DissolveRequested.Invoke(item.Id);
    }

    [RelayCommand]
    private async Task UndoAsync()
    {
        if (!CanUndo || UndoRequested is null)
        {
            return;
        }

        await UndoRequested.Invoke();
    }

    private void RefreshStatusAndInterruptions(int numSpeakers, string subjectSpeaker, double overlapSec)
    {
        IReadOnlyDictionary<string, string?> labelMap = GetLabelMap();
        string subjectDisplay = FormatSpeaker(subjectSpeaker, labelMap);
        string unit = numSpeakers == 1 ? "speaker" : "speakers";
        StatusMessage = FormattableString.Invariant(
            $"{numSpeakers} {unit} · Subject: {subjectDisplay} · Overlap: {overlapSec:0.0} s");

        if (_interruptionPairs.Count > 0)
        {
            InterruptionsSummary = "Interruptions (≥ 0.3 s overlap): " + string.Join(
                ", ",
                _interruptionPairs.Select(p => FormattableString.Invariant(
                    $"{FormatSpeaker(p.Interrupter, labelMap)} → {FormatSpeaker(p.Interrupted, labelMap)} ({p.Count})")));
        }
        else
        {
            InterruptionsSummary = string.Empty;
        }
    }

    private static string FormatSpeaker(string speakerId, IReadOnlyDictionary<string, string?> labels)
    {
        if (labels.TryGetValue(speakerId, out string? label) && !string.IsNullOrWhiteSpace(label))
        {
            return $"{speakerId} ({label})";
        }

        return speakerId;
    }
}
