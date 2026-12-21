using System.Globalization;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;

namespace VeritasCue.Acoustics;

public sealed record AcousticDetectionOutput(
    IReadOnlyList<AcousticFrameSummary> Windows,
    IReadOnlyList<Cue> Cues,
    bool MultipleSpeakersSuspected,
    IReadOnlyList<ResponseLatencyMeasurement> ResponseLatencies,
    IReadOnlyList<FillerMarker> Fillers);

/// <summary>
/// Builds 1 s hop summaries, detects pitch/energy/speech-rate/pause deviation cues against baseline,
/// and runs the multi-speaker 1D k-means heuristic (SPEC §6.6).
/// </summary>
public static class AcousticCueDetector
{
    public const double MultiSpeakerClusterDeltaHz = 40.0;
    public const double MultiSpeakerMinClusterFraction = 0.20;
    public const int MinVoicedFramesPerSecond = 15; // >= 150 ms voiced in a 1 s bin

    public static AcousticDetectionOutput Detect(
        IReadOnlyList<AcousticFrameSample> frames,
        IReadOnlyList<SpeechRateSample> rateWindows,
        IReadOnlyList<PauseSample> pauses,
        BaselineStats baseline,
        SnrEstimate snr,
        Transcript transcript,
        AnalysisSettings settings,
        double totalDurationSec,
        DiarizationResult? diarization = null,
        IReadOnlyList<TimeRange>? effectiveSubjectRanges = null)
    {
        bool diarizationActive = diarization is { Enabled: true } && !string.IsNullOrWhiteSpace(diarization.SubjectSpeaker);
        string? subjectSpeaker = diarizationActive ? diarization!.SubjectSpeaker : null;
        IReadOnlyList<TimeRange>? ranges = effectiveSubjectRanges ?? settings.SubjectRanges;

        IReadOnlyList<TimeRange> overlapRanges = transcript.Segments
            .Where(s => s.Overlap && s.EndSec > s.StartSec)
            .Select(s => new TimeRange(s.StartSec, s.EndSec))
            .ToList();

        IReadOnlyList<AcousticFrameSummary> windows = BuildOneSecondWindows(frames, rateWindows, totalDurationSec);
        // F0 multi-speaker heuristic is kept only as fallback when diarization is disabled/unavailable (SPEC §6.6).
        bool multiSpeakers = !diarizationActive && DetectMultipleSpeakers(frames, totalDurationSec, ranges);

        var rawCues = new List<Cue>();
        Thresholds t = settings.Thresholds;

        // 1. VocalPitch cues (from 1 s windows with sufficient voiced frames)
        if (baseline.F0MedianHz > 0)
        {
            var pitchHits = new List<(double Start, double End, double Observed, double Z)>();
            foreach (AcousticFrameSummary w in windows)
            {
                if (w.F0MedianHz is null || w.VoicedRatio < 0.15)
                {
                    continue;
                }

                double mid = 0.5 * (w.StartSec + w.EndSec);
                if (!BaselineService.IsInRanges(mid, ranges) || IsInOverlap(mid, overlapRanges))
                {
                    continue;
                }

                double z = RobustStats.RobustZ(w.F0MedianHz.Value, baseline.F0MedianHz, baseline.F0MadHz, RobustStats.F0MadFloorHz);
                if (Math.Abs(z) >= t.PitchRobustZ)
                {
                    pitchHits.Add((w.StartSec, w.EndSec, w.F0MedianHz.Value, z));
                }
            }

            rawCues.AddRange(MergeAndCreateCues(
                pitchHits,
                CueCategory.VocalPitch,
                baseline.F0MedianHz,
                t.PitchRobustZ,
                snr.IsLowSnr,
                transcript,
                subjectSpeaker,
                (z, obs, bMed) => z > 0
                    ? ("Elevated vocal pitch", FormattableString.Invariant($"Median F0 rose to {obs:0.0} Hz vs baseline {bMed:0.0} Hz (robust z = {z:+0.0;-0.0})."))
                    : ("Lowered vocal pitch", FormattableString.Invariant($"Median F0 dropped to {obs:0.0} Hz vs baseline {bMed:0.0} Hz (robust z = {z:+0.0;-0.0})."))));
        }

        // 2. VocalEnergy cues (disabled on LowSnr or Clipping per SPEC §6.6)
        if (!snr.IsLowSnr && !snr.IsClipping)
        {
            var energyHits = new List<(double Start, double End, double Observed, double Z)>();
            foreach (AcousticFrameSummary w in windows)
            {
                if (w.VoicedRatio < 0.10 && w.RmsDb <= FrameFeatureExtractor.MinRmsDb + 1.0)
                {
                    continue;
                }

                double mid = 0.5 * (w.StartSec + w.EndSec);
                if (!BaselineService.IsInRanges(mid, ranges) || IsInOverlap(mid, overlapRanges))
                {
                    continue;
                }

                // Skip silent windows (no speech frames)
                if (!HasSpeechInWindow(frames, w.StartSec, w.EndSec))
                {
                    continue;
                }

                double z = RobustStats.RobustZ(w.RmsDb, baseline.RmsMedianDb, baseline.RmsMadDb, RobustStats.RmsMadFloorDb);
                if (Math.Abs(z) >= t.EnergyRobustZ)
                {
                    energyHits.Add((w.StartSec, w.EndSec, w.RmsDb, z));
                }
            }

            rawCues.AddRange(MergeAndCreateCues(
                energyHits,
                CueCategory.VocalEnergy,
                baseline.RmsMedianDb,
                t.EnergyRobustZ,
                isLowSnr: false,
                transcript,
                subjectSpeaker,
                (z, obs, bMed) => z > 0
                    ? ("Elevated vocal energy", FormattableString.Invariant($"Vocal intensity rose to {obs:0.0} dBFS vs baseline {bMed:0.0} dBFS (robust z = {z:+0.0;-0.0})."))
                    : ("Reduced vocal energy", FormattableString.Invariant($"Vocal intensity dropped to {obs:0.0} dBFS vs baseline {bMed:0.0} dBFS (robust z = {z:+0.0;-0.0})."))));
        }

        // 3. SpeechRate cues (5 s sliding windows)
        if (baseline.SyllablesPerSecMedian > 0)
        {
            var rateHits = new List<(double Start, double End, double Observed, double Z)>();
            foreach (SpeechRateSample r in rateWindows)
            {
                double mid = 0.5 * (r.StartSec + r.EndSec);
                if (IsInOverlap(mid, overlapRanges))
                {
                    continue;
                }

                double z = RobustStats.RobustZ(
                    r.SyllablesPerSec,
                    baseline.SyllablesPerSecMedian,
                    baseline.SyllablesPerSecMad,
                    RobustStats.RateMadFloorSylPerSec);

                if (Math.Abs(z) >= t.RateRobustZ)
                {
                    rateHits.Add((r.StartSec, r.EndSec, r.SyllablesPerSec, z));
                }
            }

            rawCues.AddRange(MergeAndCreateCues(
                rateHits,
                CueCategory.SpeechRate,
                baseline.SyllablesPerSecMedian,
                t.RateRobustZ,
                snr.IsLowSnr,
                transcript,
                subjectSpeaker,
                (z, obs, bMed) => z > 0
                    ? ("Accelerated speech rate", FormattableString.Invariant($"Speech rate rose to {obs:0.00} syl/s vs baseline {bMed:0.00} syl/s (robust z = {z:+0.0;-0.0})."))
                    : ("Slowed speech rate", FormattableString.Invariant($"Speech rate slowed to {obs:0.00} syl/s vs baseline {bMed:0.00} syl/s (robust z = {z:+0.0;-0.0})."))));
        }

        // 4. Pause cues
        rawCues.AddRange(PauseDetector.DetectPauseCues(pauses, baseline, t, snr.IsLowSnr, subjectSpeaker));

        // 5. ResponseLatency cues + measurements (only when diarization is active with multiple speakers)
        IReadOnlyList<ResponseLatencyMeasurement> latencyMeasurements = [];
        if (diarizationActive && diarization!.Turns.Count >= 2)
        {
            ResponseLatencyDetectionResult latResult = ResponseLatencyDetector.DetectWithMeasurements(
                diarization.Turns,
                subjectSpeaker!,
                transcript,
                frames,
                baseline,
                t,
                snr.IsLowSnr);
            rawCues.AddRange(latResult.Cues);
            latencyMeasurements = latResult.Measurements;
        }

        // 6. Filler cues & markers (lexicon + acoustic fallback, SPEC §7 M7.5 item 6)
        FillerDetectionResult fillerResult = FillerCueDetector.Detect(
            transcript,
            frames,
            baseline,
            snr.IsLowSnr,
            diarization,
            ranges);
        rawCues.AddRange(fillerResult.Cues);

        // Sort by StartSec and assign sequential IDs
        List<Cue> ordered = rawCues
            .OrderBy(c => c.StartSec)
            .ThenBy(c => c.Category)
            .Select((c, idx) => c with { Id = string.Create(CultureInfo.InvariantCulture, $"ac{idx + 1:D4}") })
            .ToList();

        return new AcousticDetectionOutput(windows, ordered, multiSpeakers, latencyMeasurements, fillerResult.Markers);
    }

    /// <summary>
    /// Heuristic MultipleSpeakersSuspected (SPEC §6.6):
    /// F0 median of 10 s windows forms two clusters &gt; 40 Hz apart covering &gt;= 20% each (k-means k=2).
    /// </summary>
    public static bool DetectMultipleSpeakers(
        IReadOnlyList<AcousticFrameSample> frames,
        double totalDurationSec,
        IReadOnlyList<TimeRange>? subjectRanges = null)
    {
        if (frames.Count == 0 || totalDurationSec < 20.0)
        {
            return false;
        }

        var tenSecMedians = new List<double>();
        for (double start = 0.0; start < totalDurationSec; start += 10.0)
        {
            double end = Math.Min(totalDurationSec, start + 10.0);
            if (!BaselineService.IsInRanges(0.5 * (start + end), subjectRanges))
            {
                continue;
            }

            int iStart = Math.Max(0, (int)Math.Floor(start / FrameFeatureExtractor.HopSec));
            int iEnd = Math.Min(frames.Count, (int)Math.Ceiling(end / FrameFeatureExtractor.HopSec));
            var f0s = new List<double>();
            for (int i = iStart; i < iEnd; i++)
            {
                if (frames[i].IsSpeech && frames[i].F0Hz is > 0)
                {
                    f0s.Add(frames[i].F0Hz!.Value);
                }
            }

            if (f0s.Count >= 30) // >= 300 ms voiced in the 10 s window
            {
                tenSecMedians.Add(RobustStats.Median(f0s));
            }
        }

        if (tenSecMedians.Count < 4)
        {
            return false;
        }

        double c0 = tenSecMedians.Min();
        double c1 = tenSecMedians.Max();
        if (c1 - c0 <= MultiSpeakerClusterDeltaHz)
        {
            return false;
        }

        int count0 = 0;
        int count1 = 0;

        for (int iter = 0; iter < 20; iter++)
        {
            double sum0 = 0, sum1 = 0;
            count0 = 0;
            count1 = 0;

            foreach (double v in tenSecMedians)
            {
                if (Math.Abs(v - c0) <= Math.Abs(v - c1))
                {
                    sum0 += v;
                    count0++;
                }
                else
                {
                    sum1 += v;
                    count1++;
                }
            }

            if (count0 == 0 || count1 == 0)
            {
                return false;
            }

            double nextC0 = sum0 / count0;
            double nextC1 = sum1 / count1;
            if (Math.Abs(nextC0 - c0) < 1e-4 && Math.Abs(nextC1 - c1) < 1e-4)
            {
                c0 = nextC0;
                c1 = nextC1;
                break;
            }

            c0 = nextC0;
            c1 = nextC1;
        }

        double frac0 = count0 / (double)tenSecMedians.Count;
        double frac1 = count1 / (double)tenSecMedians.Count;
        return Math.Abs(c1 - c0) > MultiSpeakerClusterDeltaHz &&
               frac0 >= MultiSpeakerMinClusterFraction &&
               frac1 >= MultiSpeakerMinClusterFraction;
    }

    private static List<AcousticFrameSummary> BuildOneSecondWindows(
        IReadOnlyList<AcousticFrameSample> frames,
        IReadOnlyList<SpeechRateSample> rateWindows,
        double totalDurationSec)
    {
        var result = new List<AcousticFrameSummary>();
        int binCount = (int)Math.Ceiling(totalDurationSec);

        for (int sec = 0; sec < binCount; sec++)
        {
            double start = sec;
            double end = Math.Min(totalDurationSec, sec + 1.0);
            int iStart = Math.Max(0, (int)Math.Floor(start / FrameFeatureExtractor.HopSec));
            int iEnd = Math.Min(frames.Count, (int)Math.Ceiling(end / FrameFeatureExtractor.HopSec));

            if (iEnd <= iStart)
            {
                continue;
            }

            var f0s = new List<double>();
            var speechRms = new List<double>();
            var allRms = new List<double>();

            for (int i = iStart; i < iEnd; i++)
            {
                AcousticFrameSample f = frames[i];
                allRms.Add(f.RmsDb);
                if (f.IsSpeech)
                {
                    speechRms.Add(f.RmsDb);
                    if (f.F0Hz is > 0)
                    {
                        f0s.Add(f.F0Hz.Value);
                    }
                }
            }

            int totalInBin = iEnd - iStart;
            double voicedRatio = f0s.Count / (double)totalInBin;
            double? f0Med = f0s.Count >= MinVoicedFramesPerSecond ? Math.Round(RobustStats.Median(f0s), 2) : null;
            double? f0Std = f0s.Count >= MinVoicedFramesPerSecond ? Math.Round(ComputeStdDev(f0s), 2) : null;
            double rmsDb = speechRms.Count > 0 ? RobustStats.Median(speechRms) : RobustStats.Median(allRms);

            double rate = FindCoveringRate(rateWindows, 0.5 * (start + end));

            result.Add(new AcousticFrameSummary(
                StartSec: Math.Round(start, 3),
                EndSec: Math.Round(end, 3),
                F0MedianHz: f0Med,
                F0StdHz: f0Std,
                RmsDb: Math.Round(rmsDb, 2),
                SyllablesPerSec: Math.Round(rate, 3),
                VoicedRatio: Math.Round(voicedRatio, 3)));
        }

        return result;
    }

    private static List<Cue> MergeAndCreateCues(
        List<(double Start, double End, double Observed, double Z)> hits,
        CueCategory category,
        double baselineMedian,
        double threshold,
        bool isLowSnr,
        Transcript transcript,
        string? subjectSpeaker,
        Func<double, double, double, (string Title, string Explanation)> describe)
    {
        if (hits.Count == 0)
        {
            return [];
        }

        hits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var cues = new List<Cue>();

        double curStart = hits[0].Start;
        double curEnd = hits[0].End;
        double peakObs = hits[0].Observed;
        double peakZ = hits[0].Z;

        void Flush()
        {
            double absZ = Math.Abs(peakZ);
            Severity severity = RobustStats.SeverityFromRobustZ(absZ);
            double confidence = RobustStats.ConfidenceFromRobustZ(absZ, threshold);
            if (isLowSnr)
            {
                confidence = Math.Round(confidence * 0.5, 3);
            }

            (string title, string explanation) = describe(peakZ, peakObs, baselineMedian);
            string? segId = FindOverlappingSegmentId(transcript, curStart, curEnd);

            var metrics = new Dictionary<string, double>
            {
                ["observed"] = Math.Round(peakObs, 3),
                ["baselineMedian"] = Math.Round(baselineMedian, 3),
                ["robustZ"] = Math.Round(peakZ, 3),
            };

            cues.Add(new Cue(
                Id: string.Empty,
                Category: category,
                Source: CueSource.Acoustic,
                Severity: severity,
                Confidence: confidence,
                StartSec: Math.Round(curStart, 3),
                EndSec: Math.Round(curEnd, 3),
                Title: title,
                Explanation: explanation,
                Evidence: [new Evidence(segId, Quote: null, Metrics: metrics)],
                RelatedCueIds: [],
                Speaker: subjectSpeaker));
        }

        for (int i = 1; i < hits.Count; i++)
        {
            (double start, double end, double obs, double z) = hits[i];
            bool samePolarity = Math.Sign(z) == Math.Sign(peakZ);
            if (samePolarity && start <= curEnd + 0.5)
            {
                curEnd = Math.Max(curEnd, end);
                if (Math.Abs(z) > Math.Abs(peakZ))
                {
                    peakZ = z;
                    peakObs = obs;
                }
            }
            else
            {
                Flush();
                curStart = start;
                curEnd = end;
                peakObs = obs;
                peakZ = z;
            }
        }

        Flush();
        return cues;
    }

    private static bool IsInOverlap(double timeSec, IReadOnlyList<TimeRange> overlapRanges)
    {
        if (overlapRanges.Count == 0)
        {
            return false;
        }

        foreach (TimeRange r in overlapRanges)
        {
            if (timeSec >= r.StartSec && timeSec <= r.EndSec)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSpeechInWindow(IReadOnlyList<AcousticFrameSample> frames, double startSec, double endSec)
    {
        int iStart = Math.Max(0, (int)Math.Floor(startSec / FrameFeatureExtractor.HopSec));
        int iEnd = Math.Min(frames.Count, (int)Math.Ceiling(endSec / FrameFeatureExtractor.HopSec));
        int speechCount = 0;
        for (int i = iStart; i < iEnd; i++)
        {
            if (frames[i].IsSpeech)
            {
                speechCount++;
            }
        }

        return speechCount >= 10; // >= 100 ms of speech in the 1 s window
    }

    private static double FindCoveringRate(IReadOnlyList<SpeechRateSample> rates, double timeSec)
    {
        if (rates.Count == 0)
        {
            return 0.0;
        }

        double best = 0.0;
        double bestDist = double.MaxValue;
        foreach (SpeechRateSample r in rates)
        {
            if (timeSec >= r.StartSec && timeSec <= r.EndSec)
            {
                double dist = Math.Abs(timeSec - (0.5 * (r.StartSec + r.EndSec)));
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = r.SyllablesPerSec;
                }
            }
        }

        return best;
    }

    private static string? FindOverlappingSegmentId(Transcript transcript, double startSec, double endSec)
    {
        string? bestId = null;
        double bestOverlap = 0.0;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            double overlap = Math.Min(endSec, seg.EndSec) - Math.Max(startSec, seg.StartSec);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                bestId = seg.Id;
            }
        }

        return bestId;
    }

    private static double ComputeStdDev(List<double> values)
    {
        if (values.Count < 2)
        {
            return 0.0;
        }

        double mean = values.Average();
        double sumSq = 0.0;
        foreach (double v in values)
        {
            double d = v - mean;
            sumSq += d * d;
        }

        return Math.Sqrt(sumSq / values.Count);
    }
}
