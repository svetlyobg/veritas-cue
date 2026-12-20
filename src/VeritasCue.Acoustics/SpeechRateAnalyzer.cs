using System.Diagnostics;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Acoustics;

/// <summary>
/// Computes articulation/speech rate (syllables/sec) over a 5 s sliding window with 1 s hop
/// using <see cref="LanguageHeuristics.EstimateSyllables"/> (SPEC §3.3 &amp; §6.6).
/// Windows shorter than the full 5 s, extending past the last word, with &lt; 2 s of detected speech,
/// or exceeding <see cref="MaxPlausibleSyllablesPerSec"/> (ASR-timing artifacts) are skipped.
/// </summary>
public static class SpeechRateAnalyzer
{
    public const double WindowSec = 5.0;
    public const double HopSec = 1.0;
    public const double MinVoicedSpeechSec = 2.0;
    public const double MaxPlausibleSyllablesPerSec = 9.0;

    public static IReadOnlyList<SpeechRateSample> Analyze(
        Transcript transcript,
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech,
        double totalDurationSec,
        IReadOnlyList<TimeRange>? subjectRanges = null,
        string? subjectSpeaker = null,
        Action<string>? debugLog = null)
    {
        var words = new List<(double MidSec, int Syllables)>();
        double lastWordEndSec = 0.0;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            if (seg.Overlap ||
                (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                 seg.Speaker is not null &&
                 !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal)))
            {
                continue;
            }

            LanguageCode lang = seg.Language != LanguageCode.Unknown
                ? seg.Language
                : transcript.DetectedLanguage;

            foreach (TranscriptWord w in seg.Words)
            {
                double wMid = 0.5 * (w.StartSec + w.EndSec);
                if (!BaselineService.IsInRanges(wMid, subjectRanges))
                {
                    continue;
                }

                if (w.EndSec > lastWordEndSec)
                {
                    lastWordEndSec = w.EndSec;
                }

                int syl = LanguageHeuristics.EstimateSyllables(w.Text, lang);
                if (syl > 0)
                {
                    words.Add((wMid, syl));
                }
            }
        }

        double effectiveEndSec = Math.Min(totalDurationSec, lastWordEndSec);
        if (words.Count == 0 || effectiveEndSec < WindowSec - 1e-9)
        {
            return [];
        }

        var result = new List<SpeechRateSample>();
        int maxStart = (int)Math.Floor(effectiveEndSec - WindowSec + 1e-9);

        for (double start = 0.0; start <= maxStart + 1e-9; start += HopSec)
        {
            double end = start + WindowSec;
            if (end > effectiveEndSec + 1e-9)
            {
                break;
            }

            double mid = 0.5 * (start + end);
            if (!BaselineService.IsInRanges(mid, subjectRanges))
            {
                continue;
            }

            double speechSec = CountSpeechSeconds(frames, isSpeech, start, end, subjectRanges);
            if (speechSec < MinVoicedSpeechSec)
            {
                continue;
            }

            int syllables = 0;
            foreach ((double wMid, int wSyl) in words)
            {
                if (wMid >= start && wMid <= end)
                {
                    syllables += wSyl;
                }
            }

            if (syllables <= 0)
            {
                continue;
            }

            double rate = syllables / speechSec;
            if (rate > MaxPlausibleSyllablesPerSec)
            {
                string msg = FormattableString.Invariant(
                    $"Dropping implausible speech-rate window [{start:0.0}-{end:0.0}s]: {rate:0.00} syl/s (> {MaxPlausibleSyllablesPerSec:0.0} syl/s ASR-timing artifact).");
                Debug.WriteLine(msg);
                debugLog?.Invoke(msg);
                continue;
            }

            result.Add(new SpeechRateSample(
                StartSec: Math.Round(start, 3),
                EndSec: Math.Round(end, 3),
                SyllablesPerSec: Math.Round(rate, 3),
                SpeechSec: Math.Round(speechSec, 3)));
        }

        return result;
    }

    private static double CountSpeechSeconds(
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech,
        double startSec,
        double endSec,
        IReadOnlyList<TimeRange>? subjectRanges)
    {
        int startIdx = Math.Max(0, (int)Math.Floor(startSec / FrameFeatureExtractor.HopSec));
        int endIdx = Math.Min(Math.Min(frames.Count, isSpeech.Length), (int)Math.Ceiling(endSec / FrameFeatureExtractor.HopSec));
        int count = 0;
        for (int i = startIdx; i < endIdx; i++)
        {
            if (isSpeech[i] && BaselineService.IsInRanges(0.5 * (frames[i].StartSec + frames[i].EndSec), subjectRanges))
            {
                count++;
            }
        }

        return count * FrameFeatureExtractor.HopSec;
    }
}
