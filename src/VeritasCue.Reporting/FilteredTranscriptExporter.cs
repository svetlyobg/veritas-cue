using System.Globalization;
using System.Text;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;

namespace VeritasCue.Reporting;

/// <summary>
/// Exports a filtered subset of transcript segments as a UTF-8 (no BOM) Markdown document (M7.1 item 4).
/// </summary>
public static class FilteredTranscriptExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static Task ExportAsync(
        AnalysisReport report,
        IReadOnlyList<TranscriptSegment> filteredSegments,
        string filterSummary,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(filteredSegments);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string markdown = Render(report, filteredSegments, filterSummary);
        return JobStore.WriteTextAtomicAsync(outputPath, markdown, cancellationToken);
    }

    public static string Render(
        AnalysisReport report,
        IReadOnlyList<TranscriptSegment> filteredSegments,
        string filterSummary)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(filteredSegments);

        var sb = new StringBuilder(2048);
        string title = !string.IsNullOrWhiteSpace(report.Source.Title)
            ? report.Source.Title
            : Path.GetFileName(report.Source.LocalPath);

        sb.Append("# Filtered Transcript: ").Append(title).Append("\n\n");
        sb.Append("- **Source:** `").Append(report.Source.OriginalInput).Append("`\n");
        sb.Append("- **Filter:** ").Append(string.IsNullOrWhiteSpace(filterSummary) ? "All" : filterSummary).Append('\n');
        sb.Append("- **Segments:** ").Append(filteredSegments.Count.ToString(Inv))
            .Append(" / ").Append(report.Transcript.Segments.Count.ToString(Inv)).Append("\n\n");
        sb.Append("> **Disclaimer:** ").Append(report.Disclaimer).Append("\n\n");

        if (filteredSegments.Count == 0)
        {
            sb.Append("_No transcript segments match the active filter._\n");
            return sb.ToString();
        }

        string? subjectSpeaker = report.Diarization is { Enabled: true }
            ? report.Diarization.SubjectSpeaker
            : null;
        Dictionary<string, string?> speakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        var cuesBySegment = new Dictionary<string, List<Cue>>(StringComparer.Ordinal);
        foreach (Cue cue in report.Cues)
        {
            foreach (string segId in cue.Evidence
                         .Select(e => e.SegmentId)
                         .Where(id => !string.IsNullOrWhiteSpace(id))
                         .Distinct(StringComparer.Ordinal)!)
            {
                if (!cuesBySegment.TryGetValue(segId!, out List<Cue>? list))
                {
                    list = [];
                    cuesBySegment[segId!] = list;
                }

                list.Add(cue);
            }
        }

        foreach (TranscriptSegment seg in filteredSegments)
        {
            sb.Append("- `[").Append(FormatTime(seg.StartSec)).Append('–').Append(FormatTime(seg.EndSec)).Append("]` ");

            if (!string.IsNullOrWhiteSpace(seg.Speaker))
            {
                bool isSubject = string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal);
                speakerLabels.TryGetValue(seg.Speaker, out string? customLabel);

                sb.Append("**").Append(seg.Speaker);
                if (!string.IsNullOrWhiteSpace(customLabel) && isSubject)
                {
                    sb.Append(" (").Append(customLabel).Append(", subject)");
                }
                else if (isSubject)
                {
                    sb.Append(" (subject)");
                }
                else if (!string.IsNullOrWhiteSpace(customLabel))
                {
                    sb.Append(" (").Append(customLabel).Append(')');
                }

                sb.Append(":** ");
            }
            else
            {
                sb.Append("**(unassigned):** ");
            }

            if (seg.Overlap)
            {
                sb.Append("_[overlap]_ ");
            }

            sb.Append(seg.Text);

            if (cuesBySegment.TryGetValue(seg.Id, out List<Cue>? segCues) && segCues.Count > 0)
            {
                string tags = string.Join(", ", segCues.Select(c => $"{c.Id}:{c.Category}"));
                sb.Append(" ⚑ `(").Append(tags).Append(")`");
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string FormatTime(double sec)
    {
        double clamped = Math.Max(0.0, sec);
        int totalTenths = (int)Math.Round(clamped * 10.0, MidpointRounding.AwayFromZero);
        int minutes = totalTenths / 600;
        int remTenths = totalTenths % 600;
        int seconds = remTenths / 10;
        int tenths = remTenths % 10;
        return string.Create(Inv, $"{minutes:00}:{seconds:00}.{tenths:0}");
    }
}
