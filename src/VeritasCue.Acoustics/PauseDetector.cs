using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Acoustics;

/// <summary>
/// Extracts intra-turn pauses from word timestamps (with VAD-gap fallback when transcript has no words)
/// and detects unusual pause cues per SPEC §6.6.
/// </summary>
public static class PauseDetector
{
    public const double MaxSameTurnInterSegmentGapSec = 3.0;
    public const double MaxPauseCueSec = 5.0;
    public const double MinTrackedGapSec = 0.15;

    public static IReadOnlyList<PauseSample> ExtractPauses(
        Transcript transcript,
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech,
        IReadOnlyList<TimeRange>? subjectRanges = null,
        string? subjectSpeaker = null)
    {
        var pauses = new List<PauseSample>();

        if (SrtReader.IsSrtImport(transcript))
        {
            // Word timings in SRT imports are synthetic (proportional by character count).
            // Suppress intra-cue pauses; keep only cue-boundary gaps derived from SRT timestamps.
            TranscriptSegment? prevSeg = null;
            foreach (TranscriptSegment seg in transcript.Segments)
            {
                if (seg.Overlap ||
                    (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                     seg.Speaker is not null &&
                     !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal)))
                {
                    prevSeg = null;
                    continue;
                }

                if (prevSeg is not null &&
                    !string.Equals(SrtReader.GetBaseCueId(prevSeg.Id), SrtReader.GetBaseCueId(seg.Id), StringComparison.Ordinal))
                {
                    double gap = seg.StartSec - prevSeg.EndSec;
                    if (gap >= MinTrackedGapSec && gap <= MaxSameTurnInterSegmentGapSec)
                    {
                        double mid = 0.5 * (prevSeg.EndSec + seg.StartSec);
                        if (BaselineService.IsInRanges(mid, subjectRanges))
                        {
                            pauses.Add(new PauseSample(
                                StartSec: Math.Round(prevSeg.EndSec, 3),
                                EndSec: Math.Round(seg.StartSec, 3),
                                DurationSec: Math.Round(gap, 3),
                                SegmentId: seg.Id));
                        }
                    }
                }

                prevSeg = seg;
            }

            return pauses;
        }

        bool hasWords = transcript.Segments.Any(s => s.Words.Count > 0);

        if (hasWords)
        {
            TranscriptWord? prevWord = null;
            string? prevSegId = null;

            foreach (TranscriptSegment seg in transcript.Segments)
            {
                // Skip non-subject or overlapping segments and break turn continuity (SPEC §6.6).
                if (seg.Overlap ||
                    (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                     seg.Speaker is not null &&
                     !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal)))
                {
                    prevWord = null;
                    prevSegId = null;
                    continue;
                }

                foreach (TranscriptWord word in seg.Words)
                {
                    if (prevWord is not null)
                    {
                        double gap = word.StartSec - prevWord.EndSec;
                        bool sameSegment = string.Equals(prevSegId, seg.Id, StringComparison.Ordinal);
                        double maxAllowedGap = sameSegment ? MaxPauseCueSec : MaxSameTurnInterSegmentGapSec;

                        if (gap >= MinTrackedGapSec && gap <= maxAllowedGap)
                        {
                            double mid = 0.5 * (prevWord.EndSec + word.StartSec);
                            if (BaselineService.IsInRanges(mid, subjectRanges))
                            {
                                pauses.Add(new PauseSample(
                                    StartSec: Math.Round(prevWord.EndSec, 3),
                                    EndSec: Math.Round(word.StartSec, 3),
                                    DurationSec: Math.Round(gap, 3),
                                    SegmentId: seg.Id));
                            }
                        }
                    }

                    prevWord = word;
                    prevSegId = seg.Id;
                }
            }

            return pauses;
        }

        // Fallback for audio-only / wordless transcripts: detect silent gaps between VAD speech runs
        return ExtractVadGaps(frames, isSpeech, subjectRanges);
    }

    public static IReadOnlyList<Cue> DetectPauseCues(
        IReadOnlyList<PauseSample> pauses,
        BaselineStats baseline,
        Thresholds thresholds,
        bool isLowSnr,
        string? subjectSpeaker = null)
    {
        double cutoffSec = Math.Max(thresholds.MinPauseSec, thresholds.PauseVsBaselineFactor * baseline.PauseP95Sec);
        var cues = new List<Cue>();

        foreach (PauseSample p in pauses)
        {
            if (p.DurationSec < cutoffSec || p.DurationSec > MaxPauseCueSec)
            {
                continue;
            }

            double ratio = cutoffSec > 0 ? p.DurationSec / cutoffSec : 1.0;
            Severity severity = ratio >= 2.0 ? Severity.High
                : ratio >= 1.35 ? Severity.Medium
                : Severity.Low;

            double confidence = Math.Clamp(0.65 + (0.20 * (ratio - 1.0)), 0.60, 0.92);
            if (isLowSnr)
            {
                confidence *= 0.5;
            }

            var metrics = new Dictionary<string, double>
            {
                ["pauseSec"] = Math.Round(p.DurationSec, 3),
                ["baselineP95"] = Math.Round(baseline.PauseP95Sec, 3),
                ["thresholdSec"] = Math.Round(cutoffSec, 3),
            };

            cues.Add(new Cue(
                Id: string.Empty, // Assigned sequentially by AcousticCueDetector
                Category: CueCategory.Pause,
                Source: CueSource.Acoustic,
                Severity: severity,
                Confidence: Math.Round(confidence, 3),
                StartSec: p.StartSec,
                EndSec: p.EndSec,
                Title: "Unusually long pause",
                Explanation: FormattableString.Invariant($"{p.DurationSec:0.00} s pause detected; baseline 95th percentile is {baseline.PauseP95Sec:0.00} s (threshold {cutoffSec:0.00} s)."),
                Evidence: [new Evidence(p.SegmentId, Quote: null, Metrics: metrics)],
                RelatedCueIds: [],
                Speaker: subjectSpeaker));
        }

        return cues;
    }

    private static List<PauseSample> ExtractVadGaps(
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech,
        IReadOnlyList<TimeRange>? subjectRanges)
    {
        var gaps = new List<PauseSample>();
        int n = Math.Min(frames.Count, isSpeech.Length);
        int i = 0;

        // Skip leading silence
        while (i < n && !isSpeech[i])
        {
            i++;
        }

        while (i < n)
        {
            // Advance through speech run
            while (i < n && isSpeech[i])
            {
                i++;
            }

            if (i >= n)
            {
                break;
            }

            int gapStartIdx = i;
            while (i < n && !isSpeech[i])
            {
                i++;
            }

            // Ignore trailing silence
            if (i >= n)
            {
                break;
            }

            double startSec = frames[gapStartIdx].StartSec;
            double endSec = frames[i].StartSec;
            double dur = endSec - startSec;

            if (dur >= MinTrackedGapSec && dur <= MaxPauseCueSec)
            {
                double mid = 0.5 * (startSec + endSec);
                if (BaselineService.IsInRanges(mid, subjectRanges))
                {
                    gaps.Add(new PauseSample(
                        StartSec: Math.Round(startSec, 3),
                        EndSec: Math.Round(endSec, 3),
                        DurationSec: Math.Round(dur, 3),
                        SegmentId: null));
                }
            }
        }

        return gaps;
    }
}
