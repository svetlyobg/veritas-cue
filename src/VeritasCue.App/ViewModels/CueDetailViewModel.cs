using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using VeritasCue.App.Converters;
using VeritasCue.Core.Models;

namespace VeritasCue.App.ViewModels;

public sealed record EvidenceDisplayItem(string? SegmentId, string? Quote, string MetricsText);

public sealed partial class CueDetailViewModel : ObservableObject
{
    [ObservableProperty]
    private Cue? _selectedCue;

    [ObservableProperty]
    private string _headerTitle = "Select a cue on the timeline or transcript";

    [ObservableProperty]
    private string _metaSummary = string.Empty;

    [ObservableProperty]
    private string _explanation = string.Empty;

    [ObservableProperty]
    private string _categoryColorHex = "#8892A0";

    public ObservableCollection<EvidenceDisplayItem> EvidenceItems { get; } = [];
    public ObservableCollection<string> RelatedCueIds { get; } = [];

    partial void OnSelectedCueChanged(Cue? value)
    {
        EvidenceItems.Clear();
        RelatedCueIds.Clear();

        if (value is null)
        {
            HeaderTitle = "Select a cue on the timeline or transcript";
            MetaSummary = string.Empty;
            Explanation = string.Empty;
            CategoryColorHex = "#8892A0";
            return;
        }

        HeaderTitle = value.Title;
        CategoryColorHex = CueCategoryToBrushConverter.GetHex(value.Category);
        string timeSpan = $"{SecondsToTimestampConverter.Format(value.StartSec)}–{SecondsToTimestampConverter.Format(value.EndSec)}";
        string speakerPart = !string.IsNullOrWhiteSpace(value.Speaker) ? $" · Speaker {value.Speaker}" : string.Empty;
        MetaSummary = FormattableString.Invariant(
            $"{value.Category} · {value.Severity} · conf {value.Confidence:0.00} · [{timeSpan}] · {value.Source}{speakerPart}");
        Explanation = value.Explanation;

        foreach (Evidence ev in value.Evidence)
        {
            string metricsText = ev.Metrics is { Count: > 0 }
                ? string.Join("  |  ", ev.Metrics
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}: {kv.Value:0.###}")))
                : string.Empty;

            EvidenceItems.Add(new EvidenceDisplayItem(ev.SegmentId, ev.Quote, metricsText));
        }

        foreach (string relId in value.RelatedCueIds)
        {
            RelatedCueIds.Add(relId);
        }
    }
}
