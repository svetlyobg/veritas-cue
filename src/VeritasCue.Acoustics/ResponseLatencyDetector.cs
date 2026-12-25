using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Acoustics;

public sealed record ResponseLatencyDetectionResult(
    IReadOnlyList<Cue> Cues,
    IReadOnlyList<ResponseLatencyMeasurement> Measurements);

/// <summary>
/// Detects <see cref="CueCategory.ResponseLatency"/> cues per SPEC §6.6:
/// gap between the end of another speaker's turn and the start of the subject's next turn,
/// gated by a question ending (<c>?</c> in transcript or rising-F0 final 300 ms).
/// </summary>
public static class ResponseLatencyDetector
{
    public const double MinLatencyCueSec = 1.0;
    public const double MaxLatencySec = 10.0;
    public const int MinBaselineLatencies = 3;
    public const double FinalRisingWindowSec = 0.30;
    public const double MinRisingF0DeltaHz = 15.0;
    public const double MinRisingF0Ratio = 1.10;
    public const double MaxContiguousVadSpeechSec = 0.60;
    public const double MinShortVocalisationSec = 0.05;
    public const double ShortVocalisationConfidenceFactor = 0.75;

    public static IReadOnlyList<Cue> Detect(
        IReadOnlyList<SpeakerTurn> turns,
        string subjectSpeaker,
        Transcript transcript,
        IReadOnlyList<AcousticFrameSample> frames,
        BaselineStats baseline,
        Thresholds thresholds,
        bool isLowSnr)
    {
        return DetectWithMeasurements(turns, subjectSpeaker, transcript, frames, baseline, thresholds, isLowSnr).Cues;
    }

    public static ResponseLatencyDetectionResult DetectWithMeasurements(
        IReadOnlyList<SpeakerTurn> turns,
        string subjectSpeaker,
        Transcript transcript,
        IReadOnlyList<AcousticFrameSample> frames,
        BaselineStats baseline,
        Thresholds thresholds,
        bool isLowSnr)
    {
        if (turns.Count < 2 || string.IsNullOrWhiteSpace(subjectSpeaker))
        {
            return new ResponseLatencyDetectionResult([], []);
        }

        List<SpeakerTurn> ordered = CoalesceSameSpeakerTurns(turns);

        bool isSrtImport = SrtReader.IsSrtImport(transcript);
        var pairs = new List<(SpeakerTurn Prompt, SpeakerTurn Answer, double GapSec, double GapStartSec, double GapEndSec, bool HasShortVocalisation)>();
        for (int i = 1; i < ordered.Count; i++)
        {
            SpeakerTurn prev = ordered[i - 1];
            SpeakerTurn curr = ordered[i];

            if (string.Equals(prev.Speaker, subjectSpeaker, StringComparison.Ordinal) ||
                !string.Equals(curr.Speaker, subjectSpeaker, StringComparison.Ordinal))
            {
                continue;
            }

            if (isSrtImport)
            {
                TranscriptSegment? promptSeg = FindBoundarySegmentForTurn(transcript, prev, pickLast: true);
                TranscriptSegment? answerSeg = FindBoundarySegmentForTurn(transcript, curr, pickLast: false);
                if (promptSeg is null || answerSeg is null)
                {
                    continue;
                }

                // Suppress when both turns fall inside the same original SRT cue.
                if (string.Equals(
                    SrtReader.GetBaseCueId(promptSeg.Id),
                    SrtReader.GetBaseCueId(answerSeg.Id),
                    StringComparison.Ordinal))
                {
                    continue;
                }

                // Keep cue-boundary latency only when the gap comes from SRT cue timestamps.
                double srtGap = answerSeg.StartSec - promptSeg.EndSec;
                if (srtGap <= 0.0 || srtGap > MaxLatencySec)
                {
                    continue;
                }

                (bool srtReject, bool srtShortVoc) = InspectGapSpeech(promptSeg.EndSec, answerSeg.StartSec, ordered, transcript, frames);
                if (srtReject)
                {
                    continue;
                }

                pairs.Add((prev, curr, srtGap, promptSeg.EndSec, answerSeg.StartSec, srtShortVoc));
                continue;
            }

            double gap = curr.StartSec - prev.EndSec;
            // Negative gaps (interruptions/overlap) and very long unrelated silences are not cues.
            if (gap < 0.0 || gap > MaxLatencySec)
            {
                continue;
            }

            (bool reject, bool shortVoc) = InspectGapSpeech(prev.EndSec, curr.StartSec, ordered, transcript, frames);
            if (reject)
            {
                continue;
            }

            pairs.Add((prev, curr, gap, prev.EndSec, curr.StartSec, shortVoc));
        }

        if (pairs.Count == 0)
        {
            return new ResponseLatencyDetectionResult([], []);
        }

        List<double> baselineLatencies = pairs
            .Where(p => p.Answer.StartSec >= baseline.WindowStartSec && p.Prompt.EndSec <= baseline.WindowEndSec)
            .Select(p => p.GapSec)
            .ToList();

        bool hasBaseline = baselineLatencies.Count >= MinBaselineLatencies;
        double baselineMedian = hasBaseline ? RobustStats.Median(baselineLatencies) : 0.0;
        double cutoffSec = hasBaseline
            ? Math.Max(MinLatencyCueSec, thresholds.PauseVsBaselineFactor * baselineMedian)
            : MinLatencyCueSec;

        var cues = new List<Cue>();
        var measurements = new List<ResponseLatencyMeasurement>(pairs.Count);
        foreach (var (prompt, answer, gap, gapStartSec, gapEndSec, hasShortVocalisation) in pairs)
        {
            bool qPunct = EndedWithQuestionMark(transcript, prompt);
            bool qF0 = HasRisingFinalF0(frames, prompt);
            bool isQuestion = qPunct || qF0;
            bool exceeds = gap >= cutoffSec && isQuestion;

            measurements.Add(new ResponseLatencyMeasurement(
                PromptEndSec: Math.Round(gapStartSec, 3),
                AnswerStartSec: Math.Round(gapEndSec, 3),
                LatencySec: Math.Round(gap, 3),
                ThresholdSec: Math.Round(cutoffSec, 3),
                ExceedsThreshold: exceeds,
                PromptSpeaker: prompt.Speaker,
                AnswerSpeaker: answer.Speaker,
                IsQuestion: isQuestion));

            if (!exceeds)
            {
                continue;
            }

            double ratio = cutoffSec > 0 ? gap / cutoffSec : 1.0;
            Severity severity = ratio >= 2.0 ? Severity.High
                : ratio >= 1.35 ? Severity.Medium
                : Severity.Low;

            double confidence = Math.Clamp(0.65 + (0.20 * (ratio - 1.0)), 0.60, 0.92);
            if (!hasBaseline)
            {
                confidence *= 0.5;
            }

            if (isLowSnr)
            {
                confidence *= 0.5;
            }

            if (hasShortVocalisation)
            {
                confidence *= ShortVocalisationConfidenceFactor;
            }

            TranscriptSegment? answerSeg = FindBestSegment(transcript, answer.StartSec, answer.EndSec, subjectSpeaker);
            var metrics = new Dictionary<string, double>
            {
                ["latencySec"] = Math.Round(gap, 3),
                ["thresholdSec"] = Math.Round(cutoffSec, 3),
                ["baselineSampleCount"] = baselineLatencies.Count,
                ["questionByPunctuation"] = qPunct ? 1.0 : 0.0,
                ["questionByRisingF0"] = qF0 ? 1.0 : 0.0,
            };
            if (hasBaseline)
            {
                metrics["baselineMedianSec"] = Math.Round(baselineMedian, 3);
            }

            if (hasShortVocalisation)
            {
                metrics["gapContainsShortVocalisation"] = 1.0;
            }

            string explanation = hasBaseline
                ? FormattableString.Invariant($"{gap:0.00} s response latency after question from {prompt.Speaker}; baseline median is {baselineMedian:0.00} s (threshold {cutoffSec:0.00} s).")
                : FormattableString.Invariant($"{gap:0.00} s response latency after question from {prompt.Speaker} (threshold {cutoffSec:0.00} s; insufficient baseline turns).");

            cues.Add(new Cue(
                Id: string.Empty,
                Category: CueCategory.ResponseLatency,
                Source: CueSource.Acoustic,
                Severity: severity,
                Confidence: Math.Round(confidence, 3),
                StartSec: Math.Round(gapStartSec, 3),
                EndSec: Math.Round(gapEndSec, 3),
                Title: "Delayed response after question",
                Explanation: explanation,
                Evidence: [new Evidence(answerSeg?.Id, answerSeg?.Text, metrics)],
                RelatedCueIds: [],
                Speaker: subjectSpeaker));
        }

        return new ResponseLatencyDetectionResult(cues, measurements);
    }

    public static bool EndedWithQuestionMark(Transcript transcript, SpeakerTurn promptTurn)
    {
        TranscriptSegment? lastMatching = null;
        foreach (TranscriptSegment seg in transcript.Segments)
        {
            double ov = Math.Min(seg.EndSec, promptTurn.EndSec + 0.25) - Math.Max(seg.StartSec, promptTurn.StartSec - 0.25);
            if (ov <= 0.0)
            {
                continue;
            }

            if (seg.Speaker is not null && !string.Equals(seg.Speaker, promptTurn.Speaker, StringComparison.Ordinal))
            {
                continue;
            }

            if (lastMatching is null || seg.EndSec >= lastMatching.EndSec)
            {
                lastMatching = seg;
            }
        }

        if (lastMatching is null || string.IsNullOrWhiteSpace(lastMatching.Text))
        {
            return false;
        }

        string trimmed = lastMatching.Text.TrimEnd();
        return trimmed.EndsWith('?') ||
               trimmed.EndsWith("?\"", StringComparison.Ordinal) ||
               trimmed.EndsWith("?»", StringComparison.Ordinal);
    }

    public static bool HasRisingFinalF0(IReadOnlyList<AcousticFrameSample> frames, SpeakerTurn promptTurn)
    {
        if (frames.Count == 0)
        {
            return false;
        }

        double winEnd = promptTurn.EndSec;
        double winStart = Math.Max(promptTurn.StartSec, winEnd - FinalRisingWindowSec);
        if (winEnd - winStart < 0.12)
        {
            return false;
        }

        double mid = 0.5 * (winStart + winEnd);
        var firstHalf = new List<double>();
        var secondHalf = new List<double>();

        foreach (AcousticFrameSample f in frames)
        {
            double t = 0.5 * (f.StartSec + f.EndSec);
            if (t < winStart || t > winEnd || !f.IsSpeech || f.F0Hz is not > 0)
            {
                continue;
            }

            if (t < mid)
            {
                firstHalf.Add(f.F0Hz.Value);
            }
            else
            {
                secondHalf.Add(f.F0Hz.Value);
            }
        }

        if (firstHalf.Count < 3 || secondHalf.Count < 3)
        {
            return false;
        }

        double f0Start = RobustStats.Median(firstHalf);
        double f0End = RobustStats.Median(secondHalf);
        return (f0End - f0Start) >= MinRisingF0DeltaHz || (f0Start > 0 && f0End / f0Start >= MinRisingF0Ratio);
    }

    private static TranscriptSegment? FindBestSegment(
        Transcript transcript,
        double startSec,
        double endSec,
        string subjectSpeaker)
    {
        TranscriptSegment? best = null;
        double bestOverlap = 0.0;
        foreach (TranscriptSegment seg in transcript.Segments)
        {
            if (seg.Speaker is not null && !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal))
            {
                continue;
            }

            double ov = Math.Min(endSec, seg.EndSec) - Math.Max(startSec, seg.StartSec);
            if (ov > bestOverlap)
            {
                bestOverlap = ov;
                best = seg;
            }
        }

        return best;
    }

    private static TranscriptSegment? FindBoundarySegmentForTurn(Transcript transcript, SpeakerTurn turn, bool pickLast)
    {
        TranscriptSegment? boundaryMatchingSpeaker = null;
        TranscriptSegment? boundaryAny = null;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            double ov = Math.Min(turn.EndSec, seg.EndSec) - Math.Max(turn.StartSec, seg.StartSec);
            if (ov <= 0.0)
            {
                continue;
            }

            if (IsBetterBoundary(seg, boundaryAny, pickLast))
            {
                boundaryAny = seg;
            }

            if (seg.Speaker is null || string.Equals(seg.Speaker, turn.Speaker, StringComparison.Ordinal))
            {
                if (IsBetterBoundary(seg, boundaryMatchingSpeaker, pickLast))
                {
                    boundaryMatchingSpeaker = seg;
                }
            }
        }

        return boundaryMatchingSpeaker ?? boundaryAny;
    }

    private static List<SpeakerTurn> CoalesceSameSpeakerTurns(IReadOnlyList<SpeakerTurn> turns)
    {
        List<SpeakerTurn> sorted = turns
            .Where(t => t.EndSec > t.StartSec)
            .OrderBy(t => t.StartSec)
            .ThenBy(t => t.EndSec)
            .ToList();

        if (sorted.Count <= 1)
        {
            return sorted;
        }

        // Merge overlapping or contiguous turns belonging to the same speaker (e.g. after Merge/Assign edits).
        var merged = new List<SpeakerTurn>(sorted.Count);
        foreach (SpeakerTurn turn in sorted)
        {
            int existingIdx = -1;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (string.Equals(merged[i].Speaker, turn.Speaker, StringComparison.Ordinal) &&
                    turn.StartSec <= merged[i].EndSec + 0.05)
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                SpeakerTurn prev = merged[existingIdx];
                merged[existingIdx] = prev with { EndSec = Math.Max(prev.EndSec, turn.EndSec) };
            }
            else
            {
                merged.Add(turn);
            }
        }

        merged.Sort((a, b) =>
        {
            int cmp = a.StartSec.CompareTo(b.StartSec);
            return cmp != 0 ? cmp : a.EndSec.CompareTo(b.EndSec);
        });
        return merged;
    }

    private static (bool Reject, bool HasShortVocalisation) InspectGapSpeech(
        double gapStartSec,
        double gapEndSec,
        IReadOnlyList<SpeakerTurn> turns,
        Transcript transcript,
        IReadOnlyList<AcousticFrameSample> frames)
    {
        if (gapEndSec <= gapStartSec)
        {
            return (false, false);
        }

        // 1. Any speaker turn overlapping the interior of the gap means someone is still speaking.
        double turnLo = gapStartSec + 0.05;
        double turnHi = gapEndSec - 0.05;
        if (turnHi > turnLo)
        {
            foreach (SpeakerTurn t in turns)
            {
                if (Math.Min(t.EndSec, turnHi) - Math.Max(t.StartSec, turnLo) > 0.0)
                {
                    return (true, false);
                }
            }
        }

        // 2. Any attributed transcript segment (from any speaker) covering more than 0.15 s inside the gap.
        double segLo = gapStartSec + 0.10;
        double segHi = gapEndSec - 0.10;
        if (segHi > segLo)
        {
            foreach (TranscriptSegment seg in transcript.Segments)
            {
                if (string.IsNullOrWhiteSpace(seg.Text))
                {
                    continue;
                }

                double ov = Math.Min(seg.EndSec, segHi) - Math.Max(seg.StartSec, segLo);
                if (ov > 0.15)
                {
                    return (true, false);
                }
            }
        }

        // 3. VAD speech runs inside the gap interior: reject only on a contiguous run >= 0.6 s.
        // Shorter runs may be filled pauses/vocalisations, which are part of the delay rather than an answer.
        if (frames.Count > 0 && segHi > segLo)
        {
            double maxRunSec = 0.0;
            int runFrames = 0;
            double runStart = 0.0;
            double runEnd = 0.0;

            foreach (AcousticFrameSample f in frames)
            {
                double mid = 0.5 * (f.StartSec + f.EndSec);
                if (mid < segLo)
                {
                    continue;
                }

                if (mid > segHi)
                {
                    break;
                }

                if (f.IsSpeech)
                {
                    if (runFrames == 0)
                    {
                        runStart = f.StartSec;
                    }

                    runEnd = f.EndSec;
                    runFrames++;
                }
                else if (runFrames > 0)
                {
                    double runDur = Math.Max(runFrames * FrameFeatureExtractor.HopSec, runEnd - runStart);
                    if (runDur > maxRunSec)
                    {
                        maxRunSec = runDur;
                    }

                    runFrames = 0;
                }
            }

            if (runFrames > 0)
            {
                double runDur = Math.Max(runFrames * FrameFeatureExtractor.HopSec, runEnd - runStart);
                if (runDur > maxRunSec)
                {
                    maxRunSec = runDur;
                }
            }

            if (maxRunSec >= MaxContiguousVadSpeechSec)
            {
                return (true, false);
            }

            if (maxRunSec >= MinShortVocalisationSec)
            {
                return (false, true);
            }
        }

        return (false, false);
    }

    private static bool IsBetterBoundary(TranscriptSegment candidate, TranscriptSegment? current, bool pickLast)
    {
        if (current is null)
        {
            return true;
        }

        return pickLast
            ? candidate.EndSec > current.EndSec ||
              (candidate.EndSec == current.EndSec && candidate.StartSec > current.StartSec)
            : candidate.StartSec < current.StartSec ||
              (candidate.StartSec == current.StartSec && candidate.EndSec < current.EndSec);
    }
}
