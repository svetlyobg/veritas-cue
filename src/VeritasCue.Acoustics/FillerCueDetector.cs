using System.Globalization;
using System.Text.RegularExpressions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Acoustics;

public sealed record FillerDetectionResult(
    IReadOnlyList<FillerMarker> Markers,
    IReadOnlyList<Cue> Cues);

/// <summary>
/// Detects lexical and acoustic-fallback speech fillers (<see cref="CueCategory.Filler"/>,
/// <see cref="CueSource.Lexicon"/>, Linguistic lane) per SPEC §7 M7.5 item 6.
/// Combines a conservative bg/en filler lexicon with an acoustic fallback for non-lexical
/// filled pauses dropped by Whisper (150–600 ms VAD speech, flat F0 within ±10%, no word inside).
/// </summary>
public static class FillerCueDetector
{
    public const double MinRobustZ = 2.5;
    public const int BurstMinCount = 3;
    public const double BurstMaxTurnSec = 10.0;
    public const double RateMadFloorPerMin = 2.0;

    public const double AcousticMinDurationSec = 0.15;
    public const double AcousticMaxDurationSec = 0.60;
    public const double AcousticF0FlatTolerance = 0.10;
    public const double AcousticFlatFrameFraction = 0.85;
    public const double AcousticFallbackConfidence = 0.40;
    public const double LexiconHitConfidence = 0.80;

    private const double WordCoveragePaddingSec = 0.05;
    private const double IsolatedPauseGapSec = 0.25;
    private const double PseudoTurnGapSec = 1.5;

    private static readonly HashSet<string> BgStrictFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ъъъ", "ъъ", "ъ", "ммм", "мм", "ами", "такова", "абе",
    };

    private static readonly HashSet<string> BgConservativeFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "значи", "нали",
    };

    private static readonly HashSet<string> EnStrictFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "um", "umm", "uh", "uhh", "er", "err",
    };

    private static readonly HashSet<string> EnConservativeFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "like",
    };

    private static readonly Regex BgElongatedFillerRegex = new(@"^(ъ{2,}|м{2,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnElongatedFillerRegex = new(@"^(u+m+|u+h+|e+r+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly char[] TrimChars = [',', '.', '!', '?', ';', ':', '…', '"', '„', '“', '”', '\'', '(', ')', '[', ']', '-', '—', '–'];
    private static readonly char[] SentenceEndChars = ['.', '!', '?', '…'];

    public static FillerDetectionResult Detect(
        Transcript transcript,
        IReadOnlyList<AcousticFrameSample> frames,
        BaselineStats baseline,
        bool isLowSnr,
        DiarizationResult? diarization = null,
        IReadOnlyList<TimeRange>? effectiveSubjectRanges = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(baseline);

        bool isSrtImport = SrtReader.IsSrtImport(transcript);
        bool diarizationActive = diarization is { Enabled: true } && !string.IsNullOrWhiteSpace(diarization.SubjectSpeaker);
        string? subjectSpeaker = diarizationActive ? diarization!.SubjectSpeaker : null;

        IReadOnlyList<TimeRange> overlapRanges = transcript.Segments
            .Where(s => s.Overlap && s.EndSec > s.StartSec)
            .Select(s => new TimeRange(s.StartSec, s.EndSec))
            .ToList();

        // 1. Collect lexical filler markers across all segments (so Inspector can also count per speaker).
        var allMarkers = new List<FillerMarker>();
        foreach (TranscriptSegment seg in transcript.Segments)
        {
            if (seg.Overlap)
            {
                continue;
            }

            ExtractLexiconFillers(seg, allMarkers, allowWordGapIsolation: !isSrtImport);
        }

        // 2. Collect acoustic fallback markers ("filler?", confidence 0.4) on subject speech.
        // Disabled for SRT imports because word timings are synthetic and word-gap timing is unreliable.
        if (!isSrtImport)
        {
            ExtractAcousticFallbackFillers(
                frames,
                transcript,
                effectiveSubjectRanges,
                overlapRanges,
                subjectSpeaker,
                isLowSnr,
                allMarkers);
        }

        allMarkers.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));

        // 3. Build subject turns for per-turn filler rate cue evaluation.
        List<(double StartSec, double EndSec)> subjectTurns = BuildSubjectTurns(
            transcript,
            diarization,
            subjectSpeaker,
            effectiveSubjectRanges);

        if (subjectTurns.Count == 0 || allMarkers.Count == 0)
        {
            return new FillerDetectionResult(allMarkers, []);
        }

        // Filter markers to subject only for cue evaluation.
        List<FillerMarker> subjectMarkers = allMarkers
            .Where(m => subjectSpeaker is null ||
                        m.Speaker is null ||
                        string.Equals(m.Speaker, subjectSpeaker, StringComparison.Ordinal))
            .ToList();

        if (subjectMarkers.Count == 0)
        {
            return new FillerDetectionResult(allMarkers, []);
        }

        var turnStats = new List<(double StartSec, double EndSec, double DurationSec, double RatePerMin, List<FillerMarker> Hits)>();
        foreach (var (tStart, tEnd) in subjectTurns)
        {
            double dur = Math.Max(1.0, tEnd - tStart);
            if (IsMostlyOverlapping(tStart, tEnd, overlapRanges))
            {
                continue;
            }

            List<FillerMarker> hits = subjectMarkers
                .Where(m => m.EndSec >= tStart - 0.1 && m.StartSec <= tEnd + 0.1)
                .ToList();

            double ratePerMin = hits.Count / (dur / 60.0);
            turnStats.Add((tStart, tEnd, dur, ratePerMin, hits));
        }

        if (turnStats.Count == 0)
        {
            return new FillerDetectionResult(allMarkers, []);
        }

        // Baseline filler rate across turns in the baseline window (fallback to all turns if < 3).
        List<double> baselineRates = turnStats
            .Where(ts => ts.EndSec >= baseline.WindowStartSec && ts.StartSec <= baseline.WindowEndSec)
            .Select(ts => ts.RatePerMin)
            .ToList();

        if (baselineRates.Count < 3)
        {
            baselineRates = turnStats.Select(ts => ts.RatePerMin).ToList();
        }

        double baselineMedian = RobustStats.Median(baselineRates);
        double baselineMad = RobustStats.Mad(baselineRates, baselineMedian);

        var cues = new List<Cue>();
        foreach (var (tStart, tEnd, dur, ratePerMin, hits) in turnStats)
        {
            if (hits.Count == 0)
            {
                continue;
            }

            double robustZ = RobustStats.RobustZ(ratePerMin, baselineMedian, baselineMad, RateMadFloorPerMin);
            bool burstRule = hits.Count >= BurstMinCount && dur <= BurstMaxTurnSec;
            bool zRule = robustZ >= MinRobustZ && hits.Count >= 2;
            if (!burstRule && !zRule)
            {
                continue;
            }

            int lexCount = hits.Count(h => !h.IsAcousticFallback);
            int acCount = hits.Count - lexCount;
            double avgConf = hits.Average(h => h.Confidence);
            if (lexCount == 0)
            {
                avgConf = Math.Min(avgConf, AcousticFallbackConfidence);
                if (isLowSnr)
                {
                    avgConf *= 0.5;
                }
            }

            Severity severity = robustZ > 5.0 || hits.Count >= 6
                ? Severity.High
                : robustZ >= 3.5 || hits.Count >= 4
                    ? Severity.Medium
                    : Severity.Low;

            string title = lexCount == 0
                ? FormattableString.Invariant($"Possible fillers? ({hits.Count}×)")
                : FormattableString.Invariant($"Elevated fillers ({hits.Count}×)");

            string quote = string.Join(", ", hits.Select(h => h.Text).Take(8));
            string? segId = hits.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h.SegmentId))?.SegmentId
                ?? FindNearestSegmentId(transcript, tStart, tEnd, subjectSpeaker);

            string breakdown = acCount > 0
                ? FormattableString.Invariant($"{lexCount} lexicon, {acCount} acoustic filler?")
                : FormattableString.Invariant($"{lexCount} lexicon");

            string explanation = burstRule && !zRule
                ? FormattableString.Invariant($"{hits.Count} filler markers ({breakdown}) in a {dur:0.0} s turn (≥ {BurstMinCount} in ≤ {BurstMaxTurnSec:0} s; {ratePerMin:0.0}/min vs baseline {baselineMedian:0.0}/min).")
                : FormattableString.Invariant($"{hits.Count} filler markers ({breakdown}) in a {dur:0.0} s turn ({ratePerMin:0.0}/min vs baseline {baselineMedian:0.0}/min, robust z = {robustZ:+0.0;-0.0}).");

            var metrics = new Dictionary<string, double>
            {
                ["count"] = hits.Count,
                ["lexiconCount"] = lexCount,
                ["acousticFallbackCount"] = acCount,
                ["fillersPerMin"] = Math.Round(ratePerMin, 2),
                ["baselineMedianPerMin"] = Math.Round(baselineMedian, 2),
                ["robustZ"] = Math.Round(robustZ, 2),
                ["turnDurationSec"] = Math.Round(dur, 2),
            };

            cues.Add(new Cue(
                Id: string.Empty,
                Category: CueCategory.Filler,
                Source: CueSource.Lexicon,
                Severity: severity,
                Confidence: Math.Round(Math.Clamp(avgConf, 0.1, 0.95), 3),
                StartSec: Math.Round(hits[0].StartSec, 3),
                EndSec: Math.Round(Math.Max(hits[0].EndSec, hits[^1].EndSec), 3),
                Title: title,
                Explanation: explanation,
                Evidence: [new Evidence(segId, quote, metrics)],
                RelatedCueIds: [],
                Speaker: subjectSpeaker));
        }

        return new FillerDetectionResult(allMarkers, cues);
    }

    public static void ExtractLexiconFillers(
        TranscriptSegment seg,
        List<FillerMarker> output,
        bool allowWordGapIsolation = true)
    {
        IReadOnlyList<TranscriptWord> words = seg.Words;
        if (words.Count == 0)
        {
            return;
        }

        bool isBg = seg.Language == LanguageCode.Bg;
        bool isEn = seg.Language == LanguageCode.En;

        for (int i = 0; i < words.Count; i++)
        {
            TranscriptWord w = words[i];
            string raw = w.Text.Trim();
            string clean = CleanWord(raw);
            if (string.IsNullOrEmpty(clean))
            {
                continue;
            }

            // Multi-word fillers first ("един вид", "you know", "I mean")
            if (i + 1 < words.Count)
            {
                string nextClean = CleanWord(words[i + 1].Text.Trim());
                bool isBgMulti = (isBg || !isEn) && clean == "един" && nextClean == "вид";
                bool isEnMulti = (isEn || !isBg) &&
                    ((clean == "you" && nextClean == "know") ||
                     (clean == "i" && nextClean == "mean"));

                if (isBgMulti || isEnMulti)
                {
                    output.Add(new FillerMarker(
                        StartSec: Math.Round(w.StartSec, 3),
                        EndSec: Math.Round(Math.Max(w.EndSec, words[i + 1].EndSec), 3),
                        Text: $"{clean} {nextClean}",
                        IsAcousticFallback: false,
                        Confidence: LexiconHitConfidence,
                        SegmentId: seg.Id,
                        Speaker: seg.Speaker));
                    i++; // consume second word
                    continue;
                }
            }

            // Strict single-word fillers
            bool strictHit =
                ((isBg || !isEn) && (BgStrictFillers.Contains(clean) || BgElongatedFillerRegex.IsMatch(clean))) ||
                ((isEn || !isBg) && (EnStrictFillers.Contains(clean) || EnElongatedFillerRegex.IsMatch(clean)));

            if (strictHit)
            {
                output.Add(new FillerMarker(
                    StartSec: Math.Round(w.StartSec, 3),
                    EndSec: Math.Round(w.EndSec, 3),
                    Text: clean,
                    IsAcousticFallback: false,
                    Confidence: LexiconHitConfidence,
                    SegmentId: seg.Id,
                    Speaker: seg.Speaker));
                continue;
            }

            // Conservative fillers ("нали", "значи", "like"): sentence-initial or isolated only
            bool consHit =
                ((isBg || !isEn) && BgConservativeFillers.Contains(clean)) ||
                ((isEn || !isBg) && EnConservativeFillers.Contains(clean));

            if (consHit && IsSentenceInitialOrIsolated(words, i, allowWordGapIsolation))
            {
                output.Add(new FillerMarker(
                    StartSec: Math.Round(w.StartSec, 3),
                    EndSec: Math.Round(w.EndSec, 3),
                    Text: clean,
                    IsAcousticFallback: false,
                    Confidence: LexiconHitConfidence,
                    SegmentId: seg.Id,
                    Speaker: seg.Speaker));
            }
        }
    }

    internal static bool IsSentenceInitialOrIsolated(
        IReadOnlyList<TranscriptWord> words,
        int index,
        bool allowWordGapIsolation = true)
    {
        if (words.Count == 1)
        {
            return true;
        }

        TranscriptWord curr = words[index];
        string currRaw = curr.Text.Trim();

        // Sentence-initial: first word in segment or immediately after sentence-ending punctuation
        if (index == 0)
        {
            return true;
        }

        TranscriptWord prev = words[index - 1];
        string prevRaw = prev.Text.Trim();
        if (prevRaw.Length > 0 && SentenceEndChars.Contains(prevRaw[^1]))
        {
            return true;
        }

        // Isolated: preceded by comma or pause >= 0.25 s AND followed by comma, sentence-end, segment-end, or pause >= 0.25 s
        bool precededByBreak = (prevRaw.Length > 0 && prevRaw[^1] == ',') ||
                               (allowWordGapIsolation && curr.StartSec - prev.EndSec >= IsolatedPauseGapSec);

        bool followedByBreak = index == words.Count - 1 ||
                               (currRaw.Length > 0 && (currRaw[^1] == ',' || SentenceEndChars.Contains(currRaw[^1]))) ||
                               (allowWordGapIsolation && words[index + 1].StartSec - curr.EndSec >= IsolatedPauseGapSec);

        return precededByBreak && followedByBreak;
    }

    public static void ExtractAcousticFallbackFillers(
        IReadOnlyList<AcousticFrameSample> frames,
        Transcript transcript,
        IReadOnlyList<TimeRange>? subjectRanges,
        IReadOnlyList<TimeRange> overlapRanges,
        string? subjectSpeaker,
        bool isLowSnr,
        List<FillerMarker> output)
    {
        if (frames.Count == 0)
        {
            return;
        }

        List<(double Start, double End)> allWordSpans = transcript.Segments
            .SelectMany(s => s.Words)
            .Select(w => (w.StartSec - WordCoveragePaddingSec, w.EndSec + WordCoveragePaddingSec))
            .OrderBy(w => w.Item1)
            .ToList();

        double conf = isLowSnr ? AcousticFallbackConfidence * 0.5 : AcousticFallbackConfidence;

        int i = 0;
        while (i < frames.Count)
        {
            AcousticFrameSample f = frames[i];
            if (!IsEligibleFallbackFrame(f, subjectRanges, overlapRanges, allWordSpans))
            {
                i++;
                continue;
            }

            int runStart = i;
            var f0Values = new List<double>();
            while (i < frames.Count && IsEligibleFallbackFrame(frames[i], subjectRanges, overlapRanges, allWordSpans))
            {
                f0Values.Add(frames[i].F0Hz!.Value);
                i++;
            }

            int runEnd = i - 1;
            double startSec = frames[runStart].StartSec;
            double endSec = frames[runEnd].EndSec;
            double durationSec = endSec - startSec;

            if (durationSec < AcousticMinDurationSec || durationSec > AcousticMaxDurationSec || f0Values.Count < 8)
            {
                continue;
            }

            double medianF0 = RobustStats.Median(f0Values);
            if (medianF0 <= 0.0)
            {
                continue;
            }

            double maxDelta = medianF0 * AcousticF0FlatTolerance;
            int flatCount = f0Values.Count(v => Math.Abs(v - medianF0) <= maxDelta);
            if (flatCount >= f0Values.Count * AcousticFlatFrameFraction)
            {
                string? segId = FindNearestSegmentId(transcript, startSec, endSec, subjectSpeaker);
                output.Add(new FillerMarker(
                    StartSec: Math.Round(startSec, 3),
                    EndSec: Math.Round(endSec, 3),
                    Text: "filler?",
                    IsAcousticFallback: true,
                    Confidence: Math.Round(conf, 3),
                    SegmentId: segId,
                    Speaker: subjectSpeaker));
            }
        }
    }

    private static bool IsEligibleFallbackFrame(
        AcousticFrameSample f,
        IReadOnlyList<TimeRange>? subjectRanges,
        IReadOnlyList<TimeRange> overlapRanges,
        List<(double Start, double End)> wordSpans)
    {
        if (!f.IsSpeech || f.F0Hz is not > 0.0)
        {
            return false;
        }

        double mid = 0.5 * (f.StartSec + f.EndSec);

        if (subjectRanges is { Count: > 0 } && !InAnyRange(mid, subjectRanges))
        {
            return false;
        }

        if (overlapRanges.Count > 0 && InAnyRange(mid, overlapRanges))
        {
            return false;
        }

        foreach (var (ws, we) in wordSpans)
        {
            if (ws > mid)
            {
                break;
            }

            if (mid <= we)
            {
                return false;
            }
        }

        return true;
    }

    private static List<(double StartSec, double EndSec)> BuildSubjectTurns(
        Transcript transcript,
        DiarizationResult? diarization,
        string? subjectSpeaker,
        IReadOnlyList<TimeRange>? effectiveSubjectRanges)
    {
        if (diarization is { Enabled: true } && !string.IsNullOrWhiteSpace(subjectSpeaker))
        {
            List<(double, double)> turns = diarization.Turns
                .Where(t => string.Equals(t.Speaker, subjectSpeaker, StringComparison.Ordinal) && t.EndSec > t.StartSec)
                .OrderBy(t => t.StartSec)
                .Select(t => (t.StartSec, t.EndSec))
                .ToList();
            if (turns.Count > 0)
            {
                return turns;
            }
        }

        // Single-speaker / no-diarization fallback: group transcript segments into turns separated by > 1.5 s.
        var pseudoTurns = new List<(double StartSec, double EndSec)>();
        foreach (TranscriptSegment seg in transcript.Segments.OrderBy(s => s.StartSec))
        {
            if (effectiveSubjectRanges is { Count: > 0 } && !InAnyRange(0.5 * (seg.StartSec + seg.EndSec), effectiveSubjectRanges))
            {
                continue;
            }

            if (pseudoTurns.Count == 0 || seg.StartSec - pseudoTurns[^1].EndSec > PseudoTurnGapSec)
            {
                pseudoTurns.Add((seg.StartSec, seg.EndSec));
            }
            else
            {
                var prev = pseudoTurns[^1];
                pseudoTurns[^1] = (prev.StartSec, Math.Max(prev.EndSec, seg.EndSec));
            }
        }

        return pseudoTurns;
    }

    private static bool InAnyRange(double t, IReadOnlyList<TimeRange> ranges)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            if (t >= ranges[i].StartSec && t <= ranges[i].EndSec)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMostlyOverlapping(double startSec, double endSec, IReadOnlyList<TimeRange> overlapRanges)
    {
        double dur = endSec - startSec;
        if (dur <= 0.0 || overlapRanges.Count == 0)
        {
            return false;
        }

        double ov = 0.0;
        foreach (TimeRange r in overlapRanges)
        {
            double s = Math.Max(startSec, r.StartSec);
            double e = Math.Min(endSec, r.EndSec);
            if (e > s)
            {
                ov += e - s;
            }
        }

        return ov >= dur * 0.8;
    }

    private static string? FindNearestSegmentId(Transcript transcript, double startSec, double endSec, string? subjectSpeaker)
    {
        string? bestId = null;
        double bestGap = 2.0;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            if (subjectSpeaker is not null && seg.Speaker is not null && !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal))
            {
                continue;
            }

            double gap = Math.Max(0.0, Math.Max(startSec, seg.StartSec) - Math.Min(endSec, seg.EndSec));
            if (gap < bestGap)
            {
                bestGap = gap;
                bestId = seg.Id;
            }
        }

        return bestId;
    }

    private static string CleanWord(string raw)
    {
        return raw.Trim(TrimChars).ToLowerInvariant();
    }
}
