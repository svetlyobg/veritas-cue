using VeritasCue.Core.Models;

namespace VeritasCue.Core.Baseline;

public sealed record AcousticFrameSample(
    double StartSec,
    double EndSec,
    double RmsDb,
    double? F0Hz,
    bool IsSpeech);

public sealed record SpeechRateSample(
    double StartSec,
    double EndSec,
    double SyllablesPerSec,
    double SpeechSec);

public sealed record PauseSample(
    double StartSec,
    double EndSec,
    double DurationSec,
    string? SegmentId);

public static class BaselineService
{
    public const double GreetingSkipSpeechSec = 2.0;
    public const double MinBaselineSpeechSec = 15.0;
    public const double EarlyDurationFraction = 0.25;
    public const double DefaultPauseP95Sec = 0.5;

    /// <summary>
    /// Computes per-recording baseline statistics per SPEC §6.6:
    /// First BaselineSec (default 30 s) of detected speech starting after the first 2 s of speech.
    /// Falls back to whole-recording robust stats (IsFallback = true) when speech in the first 25%
    /// of duration is less than 15 s or when insufficient baseline speech is available.
    /// </summary>
    public static BaselineStats Compute(
        IReadOnlyList<AcousticFrameSample> frames,
        IReadOnlyList<SpeechRateSample> rateWindows,
        IReadOnlyList<PauseSample> pauses,
        double totalDurationSec,
        double baselineSec = 30.0,
        IReadOnlyList<TimeRange>? subjectRanges = null)
    {
        if (frames.Count == 0)
        {
            return new BaselineStats(
                WindowStartSec: 0,
                WindowEndSec: 0,
                SpeechSec: 0,
                IsFallback: true,
                F0MedianHz: 0,
                F0MadHz: 0,
                RmsMedianDb: -60,
                RmsMadDb: 0,
                SyllablesPerSecMedian: 0,
                SyllablesPerSecMad: 0,
                PauseP95Sec: DefaultPauseP95Sec,
                BlinksPerMinute: null,
                HeadMotionStdDeg: null);
        }

        List<AcousticFrameSample> filteredFrames = subjectRanges is { Count: > 0 }
            ? frames.Where(f => IsInRanges(0.5 * (f.StartSec + f.EndSec), subjectRanges)).ToList()
            : frames.ToList();

        if (filteredFrames.Count == 0)
        {
            filteredFrames = frames.ToList();
        }

        double hopSec = filteredFrames.Count > 1
            ? Math.Max(0.001, filteredFrames[1].StartSec - filteredFrames[0].StartSec)
            : Math.Max(0.01, filteredFrames[0].EndSec - filteredFrames[0].StartSec);

        double earlyCutoffSec = totalDurationSec * EarlyDurationFraction;
        double speechInFirstQuarterSec = 0.0;
        double totalSpeechSec = 0.0;

        foreach (AcousticFrameSample f in filteredFrames)
        {
            if (!f.IsSpeech)
            {
                continue;
            }

            totalSpeechSec += hopSec;
            if (f.StartSec < earlyCutoffSec)
            {
                speechInFirstQuarterSec += hopSec;
            }
        }

        bool isFallback = speechInFirstQuarterSec < MinBaselineSpeechSec;
        double windowStartSec = filteredFrames[0].StartSec;
        double windowEndSec = filteredFrames[^1].EndSec;
        double selectedSpeechSec = totalSpeechSec;
        List<AcousticFrameSample> baselineFrames;

        if (!isFallback)
        {
            double speechSeen = 0.0;
            double collectedSpeech = 0.0;
            bool started = false;
            var collected = new List<AcousticFrameSample>();

            foreach (AcousticFrameSample f in filteredFrames)
            {
                if (f.IsSpeech)
                {
                    speechSeen += hopSec;
                }

                if (!started)
                {
                    if (speechSeen >= GreetingSkipSpeechSec && f.IsSpeech)
                    {
                        started = true;
                        windowStartSec = f.StartSec;
                    }
                    else
                    {
                        continue;
                    }
                }

                collected.Add(f);
                windowEndSec = f.EndSec;

                if (f.IsSpeech)
                {
                    collectedSpeech += hopSec;
                    if (collectedSpeech >= baselineSec)
                    {
                        break;
                    }
                }
            }

            if (collectedSpeech < MinBaselineSpeechSec)
            {
                isFallback = true;
                baselineFrames = filteredFrames;
                windowStartSec = filteredFrames[0].StartSec;
                windowEndSec = filteredFrames[^1].EndSec;
                selectedSpeechSec = totalSpeechSec;
            }
            else
            {
                baselineFrames = collected;
                selectedSpeechSec = collectedSpeech;
            }
        }
        else
        {
            baselineFrames = filteredFrames;
        }

        List<double> f0Values = baselineFrames
            .Where(f => f.IsSpeech && f.F0Hz is > 0)
            .Select(f => f.F0Hz!.Value)
            .ToList();

        List<double> rmsValues = baselineFrames
            .Where(f => f.IsSpeech)
            .Select(f => f.RmsDb)
            .ToList();

        double f0Median = RobustStats.Median(f0Values);
        double f0Mad = RobustStats.Mad(f0Values, f0Median);

        double rmsMedian = rmsValues.Count > 0 ? RobustStats.Median(rmsValues) : -60.0;
        double rmsMad = rmsValues.Count > 0 ? RobustStats.Mad(rmsValues, rmsMedian) : 0.0;

        List<double> baselineRates = rateWindows
            .Where(w => w.EndSec >= windowStartSec && w.StartSec <= windowEndSec)
            .Select(w => w.SyllablesPerSec)
            .ToList();

        if (baselineRates.Count == 0)
        {
            baselineRates = rateWindows.Select(w => w.SyllablesPerSec).ToList();
        }

        double rateMedian = RobustStats.Median(baselineRates);
        double rateMad = RobustStats.Mad(baselineRates, rateMedian);

        List<double> baselinePauses = pauses
            .Where(p => p.StartSec >= windowStartSec && p.EndSec <= windowEndSec)
            .Select(p => p.DurationSec)
            .ToList();

        if (baselinePauses.Count == 0)
        {
            baselinePauses = pauses.Select(p => p.DurationSec).ToList();
        }

        double pauseP95 = baselinePauses.Count > 0
            ? RobustStats.Percentile(baselinePauses, 95.0)
            : DefaultPauseP95Sec;

        return new BaselineStats(
            WindowStartSec: Math.Round(windowStartSec, 3),
            WindowEndSec: Math.Round(windowEndSec, 3),
            SpeechSec: Math.Round(selectedSpeechSec, 3),
            IsFallback: isFallback,
            F0MedianHz: Math.Round(f0Median, 2),
            F0MadHz: Math.Round(f0Mad, 2),
            RmsMedianDb: Math.Round(rmsMedian, 2),
            RmsMadDb: Math.Round(rmsMad, 2),
            SyllablesPerSecMedian: Math.Round(rateMedian, 3),
            SyllablesPerSecMad: Math.Round(rateMad, 3),
            PauseP95Sec: Math.Round(pauseP95, 3),
            BlinksPerMinute: null,
            HeadMotionStdDeg: null);
    }

    public static bool IsInRanges(double timeSec, IReadOnlyList<TimeRange>? ranges)
    {
        if (ranges is null || ranges.Count == 0)
        {
            return true;
        }

        foreach (TimeRange r in ranges)
        {
            if (timeSec >= r.StartSec && timeSec <= r.EndSec)
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<TimeRange> IntersectRanges(
        IReadOnlyList<TimeRange> first,
        IReadOnlyList<TimeRange> second)
    {
        var result = new List<TimeRange>();
        foreach (TimeRange a in first)
        {
            foreach (TimeRange b in second)
            {
                double start = Math.Max(a.StartSec, b.StartSec);
                double end = Math.Min(a.EndSec, b.EndSec);
                if (end > start)
                {
                    result.Add(new TimeRange(start, end));
                }
            }
        }

        return result.OrderBy(r => r.StartSec).ThenBy(r => r.EndSec).ToList();
    }
}
