using System.Globalization;
using System.Text;
using VeritasCue.Core.Models;

namespace VeritasCue.Llm;

public sealed record TranscriptWindow(
    int Index,
    int TotalCount,
    double StartSec,
    double EndSec,
    IReadOnlyList<TranscriptSegment> ContextSegments,
    IReadOnlyList<TranscriptSegment> AnalyzedSegments);

/// <summary>
/// Splits a transcript into ~60 s / <= 1,200-token windows aligned to segment boundaries,
/// with up to 2 preceding segments as CONTEXT (SPEC §5.2 &amp; §6.7).
/// </summary>
public static class TranscriptWindowBuilder
{
    public const double MaxWindowDurationSec = 60.0;
    public const int MaxWindowTokens = 1200;
    public const int ContextSegmentCount = 2;

    public static IReadOnlyList<TranscriptWindow> BuildWindows(Transcript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);

        IReadOnlyList<TranscriptSegment> segments = transcript.Segments;
        if (segments.Count == 0)
        {
            return [];
        }

        var rawWindows = new List<(List<TranscriptSegment> Context, List<TranscriptSegment> Analyzed)>();
        int idx = 0;

        while (idx < segments.Count)
        {
            int startIdx = idx;
            double windowStart = segments[idx].StartSec;
            double tokenBudget = 0.0;
            var analyzed = new List<TranscriptSegment>();

            while (idx < segments.Count)
            {
                TranscriptSegment seg = segments[idx];
                double segTokens = EstimateTokens(seg.Text);
                double nextDuration = Math.Max(0.0, seg.EndSec - windowStart);

                if (analyzed.Count > 0 &&
                    (nextDuration > MaxWindowDurationSec || tokenBudget + segTokens > MaxWindowTokens))
                {
                    break;
                }

                analyzed.Add(seg);
                tokenBudget += segTokens;
                idx++;
            }

            int ctxStart = Math.Max(0, startIdx - ContextSegmentCount);
            var context = new List<TranscriptSegment>(startIdx - ctxStart);
            for (int c = ctxStart; c < startIdx; c++)
            {
                context.Add(segments[c]);
            }

            rawWindows.Add((context, analyzed));
        }

        var result = new List<TranscriptWindow>(rawWindows.Count);
        for (int i = 0; i < rawWindows.Count; i++)
        {
            List<TranscriptSegment> analyzed = rawWindows[i].Analyzed;
            result.Add(new TranscriptWindow(
                Index: i + 1,
                TotalCount: rawWindows.Count,
                StartSec: analyzed[0].StartSec,
                EndSec: analyzed[^1].EndSec,
                ContextSegments: rawWindows[i].Context,
                AnalyzedSegments: analyzed));
        }

        return result;
    }

    public static string FormatPassAUserMessage(
        TranscriptWindow window,
        LanguageMode languageMode,
        LanguageCode primaryLanguage,
        string? subjectSpeaker,
        IReadOnlyList<string> speakers)
    {
        ArgumentNullException.ThrowIfNull(window);

        string subject = string.IsNullOrWhiteSpace(subjectSpeaker) ? "S1" : subjectSpeaker;
        string speakerList = speakers.Count > 0 ? string.Join(", ", speakers) : subject;

        var sb = new StringBuilder(1024);
        sb.Append(FormattableString.Invariant(
            $"Language mode: {languageMode}   Primary language: {primaryLanguage.ToString().ToLowerInvariant()}\n"));
        sb.Append(FormattableString.Invariant(
            $"SUBJECT = {subject}   Speakers: {speakerList}\n"));
        sb.Append(FormattableString.Invariant(
            $"Window {window.Index}/{window.TotalCount}, {window.StartSec:0.0}–{window.EndSec:0.0} s.\n\n"));

        sb.Append("CONTEXT (previous lines, do not report):\n");
        if (window.ContextSegments.Count == 0)
        {
            sb.Append("(none)\n");
        }
        else
        {
            foreach (TranscriptSegment seg in window.ContextSegments)
            {
                sb.Append("CONTEXT ").Append(FormatSegmentLine(seg, subject)).Append('\n');
            }
        }

        sb.Append("\nANALYZE:\n");
        foreach (TranscriptSegment seg in window.AnalyzedSegments)
        {
            sb.Append(FormatSegmentLine(seg, subject)).Append('\n');
        }

        return sb.ToString();
    }

    public static string FormatPassBUserMessage(
        TranscriptWindow window,
        string? subjectSpeaker)
    {
        ArgumentNullException.ThrowIfNull(window);

        string subject = string.IsNullOrWhiteSpace(subjectSpeaker) ? "S1" : subjectSpeaker;
        var sb = new StringBuilder(1024);
        sb.Append(FormattableString.Invariant(
            $"SUBJECT = {subject}   Window {window.Index}/{window.TotalCount}, {window.StartSec:0.0}–{window.EndSec:0.0} s.\n\n"));

        foreach (TranscriptSegment seg in window.AnalyzedSegments)
        {
            sb.Append(FormatSegmentLine(seg, subject)).Append('\n');
        }

        return sb.ToString();
    }

    public static double EstimateTokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0.0;
        }

        int cyrillic = 0;
        int other = 0;
        foreach (char ch in text)
        {
            if (ch is >= '\u0400' and <= '\u04FF')
            {
                cyrillic++;
            }
            else
            {
                other++;
            }
        }

        // SPEC §6.7: chars/3.5 for Cyrillic, chars/4 for Latin
        return (cyrillic / 3.5) + (other / 4.0);
    }

    private static string FormatSegmentLine(TranscriptSegment seg, string defaultSpeaker)
    {
        string spk = string.IsNullOrWhiteSpace(seg.Speaker) ? defaultSpeaker : seg.Speaker;
        string lang = seg.Language.ToString().ToLowerInvariant();
        string overlapTag = seg.Overlap ? " [overlap]" : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"[{seg.Id}] [{seg.StartSec:0.0}-{seg.EndSec:0.0}s] [{spk}] [{lang}]{overlapTag} {seg.Text}");
    }
}
