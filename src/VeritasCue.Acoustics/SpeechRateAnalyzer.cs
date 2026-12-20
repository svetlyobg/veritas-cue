using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Acoustics;

/// <summary>
/// Computes articulation/speech rate (syllables/sec) over a 5 s sliding window with 1 s hop
/// using <see cref="LanguageHeuristics.EstimateSyllables"/> (SPEC §3.3 & §6.6).
/// Windows with &lt; 2 s of detected speech are skipped.
/// </summary>
public static class SpeechRateAnalyzer
{
    public const double WindowSec = 5.0;
    public const double HopSec = 1.0;
    public const double MinVoicedSpeechSec = 2.0;

    public static IReadOnlyList<SpeechRateSample> Analyze(
        Transcript transcript,
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech,
        double totalDurationSec,
        IReadOnlyList<TimeRange>? subjectRanges = null,
        string? subjectSpeaker = null)
    {
        var words = new List<(double MidSec, int Syllables)>();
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

                int syl = LanguageHeuristics.EstimateSyllables(w.Text, lang);
                if (syl > 0)
                {
                    words.Add((wMid, syl));
                }
            }
        }

        if (words.Count == 0 || totalDurationSec < MinVoicedSpeechSec)
        {
            return [];
        }

        var result = new List<SpeechRateSample>();
        int maxStart = (int)Math.Floor(Math.Max(0.0, totalDurationSec - MinVoicedSpeechSec));

        for (double start = 0.0; start <= maxStart + 1e-9; start += HopSec)
        {
            double end = Math.Min(totalDurationSec, start + WindowSec);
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
