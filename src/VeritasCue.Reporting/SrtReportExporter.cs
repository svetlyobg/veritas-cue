using System.Globalization;
using System.Text;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;

namespace VeritasCue.Reporting;

/// <summary>
/// Exports an attributed <see cref="AnalysisReport"/> transcript to SubRip (<c>.srt</c>) format:
/// one cue per attributed segment, prefixed with the speaker's display label (e.g. <c>"Иван: …"</c>),
/// respecting current speaker edits, with optional filtering to a selected subset of speakers.
/// </summary>
public sealed class SrtReportExporter : IReportExporter
{
    public string Format => "srt";
    public string FileExtension => ".srt";

    public static string BuildSrt(
        AnalysisReport report,
        IReadOnlySet<string>? speakerFilter = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        Dictionary<string, string?> labels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        bool filterActive = speakerFilter is { Count: > 0 };
        var sb = new StringBuilder(Math.Max(256, report.Transcript.Segments.Count * 80));
        int cueNumber = 1;

        foreach (TranscriptSegment seg in report.Transcript.Segments)
        {
            if (filterActive)
            {
                if (string.IsNullOrWhiteSpace(seg.Speaker) || !speakerFilter!.Contains(seg.Speaker))
                {
                    continue;
                }
            }

            string text = seg.Text.Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            string prefix = ResolveSpeakerPrefix(seg.Speaker, labels);
            sb.Append(cueNumber.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append(FormatTimestamp(seg.StartSec))
              .Append(" --> ")
              .Append(FormatTimestamp(Math.Max(seg.StartSec, seg.EndSec)))
              .Append("\r\n");
            sb.Append(prefix).Append(text).Append("\r\n\r\n");
            cueNumber++;
        }

        return sb.ToString();
    }

    public Task ExportAsync(
        AnalysisReport report,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        return ExportFilteredAsync(report, outputPath, speakerFilter: null, cancellationToken);
    }

    public static Task ExportFilteredAsync(
        AnalysisReport report,
        string outputPath,
        IReadOnlySet<string>? speakerFilter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string content = BuildSrt(report, speakerFilter);
        return JobStore.WriteTextAtomicAsync(outputPath, content, cancellationToken);
    }

    private static string ResolveSpeakerPrefix(string? speakerId, IReadOnlyDictionary<string, string?> labels)
    {
        if (string.IsNullOrWhiteSpace(speakerId))
        {
            return string.Empty;
        }

        if (labels.TryGetValue(speakerId, out string? customLabel) && !string.IsNullOrWhiteSpace(customLabel))
        {
            return $"{customLabel.Trim()}: ";
        }

        return $"{speakerId.Trim()}: ";
    }

    private static string FormatTimestamp(double seconds)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
        int totalHours = (int)ts.TotalHours;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2},{3:D3}",
            totalHours,
            ts.Minutes,
            ts.Seconds,
            ts.Milliseconds);
    }
}
