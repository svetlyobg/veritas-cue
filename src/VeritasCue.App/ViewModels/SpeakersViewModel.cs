using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed partial class SpeakerListItem : ObservableObject
{
    public string Id { get; }
    public string ColorHex { get; }
    public double TotalSpeechSec { get; }
    public double SpeechPercent { get; }
    public int TurnCount { get; }
    public string SummaryText { get; }

    [ObservableProperty]
    private string _label;

    [ObservableProperty]
    private bool _isSubject;

    public SpeakerListItem(
        SpeakerInfo info,
        string colorHex,
        double speechPercent,
        bool isSubject)
    {
        Id = info.Id;
        ColorHex = colorHex;
        TotalSpeechSec = info.TotalSpeechSec;
        SpeechPercent = speechPercent;
        TurnCount = info.TurnCount;
        _label = info.Label ?? string.Empty;
        _isSubject = isSubject;

        string f0Part = info.F0MedianHz.HasValue
            ? FormattableString.Invariant($" · ~{info.F0MedianHz.Value:0} Hz")
            : string.Empty;
        SummaryText = FormattableString.Invariant($"{info.Id} · {speechPercent:0.0}% · {info.TurnCount} turns{f0Part}");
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

    public ObservableCollection<SpeakerListItem> Speakers { get; } = [];

    [ObservableProperty]
    private string _statusMessage = "No speaker diarization loaded.";

    public event Func<string, Task>? SubjectChangeRequested;

    public IReadOnlyDictionary<string, string> LoadFromDiarization(DiarizationResult? diarization)
    {
        Speakers.Clear();
        var colors = new Dictionary<string, string>(StringComparer.Ordinal);

        if (diarization is null || !diarization.Enabled || diarization.Speakers.Count == 0)
        {
            StatusMessage = "Diarization disabled or single-speaker fallback.";
            return colors;
        }

        double totalSpeech = diarization.Speakers.Sum(s => s.TotalSpeechSec);
        for (int i = 0; i < diarization.Speakers.Count; i++)
        {
            SpeakerInfo info = diarization.Speakers[i];
            string hex = Palette[i % Palette.Length];
            colors[info.Id] = hex;

            double pct = totalSpeech > 0 ? (info.TotalSpeechSec / totalSpeech) * 100.0 : 0.0;
            bool isSubject = string.Equals(info.Id, diarization.SubjectSpeaker, StringComparison.Ordinal);
            Speakers.Add(new SpeakerListItem(info, hex, pct, isSubject));
        }

        string unit = diarization.NumSpeakers == 1 ? "speaker" : "speakers";
        StatusMessage = FormattableString.Invariant(
            $"{diarization.NumSpeakers} {unit} detected · Subject: {diarization.SubjectSpeaker} · Overlap: {diarization.OverlapSec:0.0} s");
        return colors;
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
}
