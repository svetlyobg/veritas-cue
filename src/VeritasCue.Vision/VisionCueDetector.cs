using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;

namespace VeritasCue.Vision;

public sealed record VisionCueDetectionResult(
    IReadOnlyList<Cue> Cues,
    double? BaselineBlinksPerMinute,
    double? BaselineHeadMotionDegPerSec,
    IReadOnlyList<QualityFlag> QualityFlags,
    IReadOnlyList<string> QualityNotes);

/// <summary>
/// Detects vision cues (blink rate, head movement, approximate gaze shift) as robust z-scores
/// vs. the subject's own baseline (SPEC §3.3, §6.8, §8).
/// </summary>
public static class VisionCueDetector
{
    public const double WindowSec = 10.0;
    public const double HopSec = 2.0;
    public const double MinFaceCoverageForCues = 0.50;
    public const double MinBlinkSampleFps = 10.0;
    public const double BlinkRateMadFloorPerMin = 3.0;
    public const double HeadMotionMadFloorDegPerSec = 1.5;
    public const double MinGazeShiftDurationSec = 1.0;

    public const string InsufficientFaceNote = "Face not visible enough for vision cues";
    public const string UncertainSubjectFaceNote = "Multiple faces detected; subject face selection may be uncertain";
    public const string LowBlinkFpsNote = "Blink rate unreliable at this frame rate";
    public const string BlinkDisabledUnresolvableNote = "Blink detection disabled (face too small / eyes not resolvable)";
    public const string GazeLimitationNote = "Gaze direction is approximate (head pose + eye ROI centroid)";

    public static VisionCueDetectionResult Detect(
        IReadOnlyList<VisionSample> samples,
        IReadOnlyList<BlinkEvent> blinks,
        double faceCoverage,
        bool multipleFacesDetected,
        bool subjectFaceUncertain,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        double blinkSampleFps = 15.0,
        IReadOnlyList<(double TimeSec, double? Ear)>? denseEarSamples = null,
        double? adaptiveEarThreshold = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(blinks);
        ArgumentNullException.ThrowIfNull(settings);

        var flags = new List<QualityFlag>();
        var notes = new List<string>();

        if (multipleFacesDetected)
        {
            flags.Add(QualityFlag.MultipleFaces);
        }

        if (subjectFaceUncertain)
        {
            if (!flags.Contains(QualityFlag.SubjectUncertain))
            {
                flags.Add(QualityFlag.SubjectUncertain);
            }

            notes.Add(UncertainSubjectFaceNote);
        }

        if (settings.SubjectRanges is { Count: > 0 } manualRanges)
        {
            samples = samples
                .Where(s => BaselineService.IsInRanges(s.TimeSec, manualRanges))
                .ToList();
            blinks = blinks
                .Where(b => BaselineService.IsInRanges(0.5 * (b.StartSec + b.EndSec), manualRanges))
                .ToList();
            if (denseEarSamples is { Count: > 0 })
            {
                denseEarSamples = denseEarSamples
                    .Where(s => BaselineService.IsInRanges(s.TimeSec, manualRanges))
                    .ToList();
            }

            faceCoverage = samples.Count > 0
                ? Math.Round(samples.Count(s => s.FaceFound) / (double)samples.Count, 3)
                : 0.0;
        }

        if (samples.Count == 0 || faceCoverage < MinFaceCoverageForCues)
        {
            flags.Add(QualityFlag.NoFace);
            notes.Add(InsufficientFaceNote);
            return new VisionCueDetectionResult([], null, null, flags, notes);
        }

        notes.Add(GazeLimitationNote);

        double startTime = samples[0].TimeSec;
        double endTime = samples[^1].TimeSec;
        double duration = endTime - startTime;
        if (duration < WindowSec)
        {
            if (flags.Count == 0)
            {
                flags.Add(QualityFlag.Ok);
            }

            return new VisionCueDetectionResult([], null, null, flags, notes);
        }

        // Determine baseline time window (align with acoustic baseline when available).
        double baselineStart = acousticBaseline?.WindowStartSec ?? startTime;
        double baselineEnd = acousticBaseline?.WindowEndSec ?? (startTime + Math.Max(15.0, settings.BaselineSec));

        // Check blink sample rate, face resolution & EAR reliability for blink cues (SPEC §6.8).
        List<double> faceHeights = samples
            .Where(s => s.FaceFound && s.FaceBox is not null)
            .Select(s => s.FaceBox!.Height)
            .ToList();
        double medianFaceHeight = faceHeights.Count > 0 ? RobustStats.Median(faceHeights) : 0.0;
        double faceVisibleSec = duration * faceCoverage;
        bool blinkEnabled = true;
        if (blinkSampleFps < MinBlinkSampleFps)
        {
            blinkEnabled = false;
            notes.Add(LowBlinkFpsNote);
        }
        else if (medianFaceHeight < BlinkDetector.MinFaceHeightForBlinkPx)
        {
            blinkEnabled = false;
            notes.Add(BlinkDisabledUnresolvableNote);
        }
        else
        {
            IEnumerable<(double TimeSec, double? Ear)> earSource = denseEarSamples is { Count: > 0 }
                ? denseEarSamples
                : samples.Select(s => (s.TimeSec, s.Ear));

            List<double> allSubjectEars = earSource
                .Where(s => s.Ear.HasValue)
                .Select(s => s.Ear!.Value)
                .ToList();

            List<double> baselineEars = earSource
                .Where(s => s.TimeSec >= baselineStart && s.TimeSec <= baselineEnd && s.Ear.HasValue)
                .Select(s => s.Ear!.Value)
                .ToList();
            if (baselineEars.Count < 10)
            {
                baselineEars = allSubjectEars;
            }

            double earThreshold = adaptiveEarThreshold ?? BlinkDetector.ComputeAdaptiveThreshold(baselineEars);
            bool reliableDistribution = BlinkDetector.IsBaselineEarReliable(allSubjectEars, earThreshold);
            double overallBlinksPerMin = faceVisibleSec >= 1.0 ? blinks.Count / (faceVisibleSec / 60.0) : 0.0;
            bool noResolvableBlinks = faceVisibleSec >= 30.0 && overallBlinksPerMin < 3.0;

            if (!reliableDistribution || noResolvableBlinks)
            {
                blinkEnabled = false;
                notes.Add(BlinkDisabledUnresolvableNote);
            }
        }

        // Build sliding 10 s windows (hop 2 s).
        var windows = BuildWindows(samples, blinks, startTime, endTime);
        if (windows.Count == 0)
        {
            if (flags.Count == 0)
            {
                flags.Add(QualityFlag.Ok);
            }

            return new VisionCueDetectionResult([], null, null, flags, notes);
        }

        List<VisionWindow> baselineWindows = windows
            .Where(w => w.StartSec >= baselineStart && w.EndSec <= baselineEnd)
            .ToList();
        if (baselineWindows.Count < 3)
        {
            baselineWindows = windows;
        }

        double confidenceMultiplier = subjectFaceUncertain ? 0.75 : 1.0;
        string? subjectSpeaker = settings.SubjectSpeaker;
        var cues = new List<Cue>();

        // 1. Blink rate cues
        double? baselineBlinksPerMin = null;
        if (blinkEnabled)
        {
            List<double> blBlinkRates = baselineWindows.Select(w => w.BlinksPerMin).ToList();
            double medBlink = RobustStats.Median(blBlinkRates);
            double madBlink = RobustStats.Mad(blBlinkRates, medBlink);
            baselineBlinksPerMin = Math.Round(medBlink, 2);

            double thresholdZ = settings.Thresholds.BlinkRateRobustZ;
            foreach (VisionWindow w in windows)
            {
                double z = RobustStats.RobustZ(w.BlinksPerMin, medBlink, madBlink, BlinkRateMadFloorPerMin);
                double absZ = Math.Abs(z);
                if (absZ < thresholdZ)
                {
                    continue;
                }

                string direction = z > 0 ? "above" : "below";
                double conf = Math.Round(Math.Clamp(RobustStats.ConfidenceFromRobustZ(absZ, thresholdZ) * confidenceMultiplier, 0.35, 0.95), 3);
                cues.Add(new Cue(
                    Id: string.Empty,
                    Category: CueCategory.Blink,
                    Source: CueSource.Vision,
                    Severity: RobustStats.SeverityFromRobustZ(absZ),
                    Confidence: conf,
                    StartSec: Math.Round(w.StartSec, 3),
                    EndSec: Math.Round(w.EndSec, 3),
                    Title: FormattableString.Invariant($"Blink rate {direction} own baseline"),
                    Explanation: FormattableString.Invariant(
                        $"Observed blink rate {w.BlinksPerMin:0.0} blinks/min vs. baseline median {medBlink:0.0} blinks/min (robust z = {z:0.00})."),
                    Evidence:
                    [
                        new Evidence(
                            SegmentId: null,
                            Quote: null,
                            Metrics: new Dictionary<string, double>
                            {
                                ["observed"] = Math.Round(w.BlinksPerMin, 2),
                                ["baselineMedian"] = Math.Round(medBlink, 2),
                                ["baselineMad"] = Math.Round(madBlink, 2),
                                ["robustZ"] = Math.Round(z, 3),
                            }),
                    ],
                    RelatedCueIds: [],
                    Speaker: subjectSpeaker));
            }
        }

        // 2. Head motion cues
        double? baselineHeadMotion = null;
        List<double> blMotion = baselineWindows
            .Where(w => w.HeadMotionDegPerSec.HasValue)
            .Select(w => w.HeadMotionDegPerSec!.Value)
            .ToList();
        if (blMotion.Count >= 3)
        {
            double medMotion = RobustStats.Median(blMotion);
            double madMotion = RobustStats.Mad(blMotion, medMotion);
            baselineHeadMotion = Math.Round(medMotion, 2);

            double thresholdZ = settings.Thresholds.HeadMotionRobustZ;
            foreach (VisionWindow w in windows)
            {
                if (!w.HeadMotionDegPerSec.HasValue)
                {
                    continue;
                }

                double obs = w.HeadMotionDegPerSec.Value;
                double z = RobustStats.RobustZ(obs, medMotion, madMotion, HeadMotionMadFloorDegPerSec);
                double absZ = Math.Abs(z);
                if (absZ < thresholdZ)
                {
                    continue;
                }

                string label = z > 0 ? "Elevated" : "Reduced";
                double conf = Math.Round(Math.Clamp(RobustStats.ConfidenceFromRobustZ(absZ, thresholdZ) * confidenceMultiplier, 0.35, 0.95), 3);
                cues.Add(new Cue(
                    Id: string.Empty,
                    Category: CueCategory.HeadMovement,
                    Source: CueSource.Vision,
                    Severity: RobustStats.SeverityFromRobustZ(absZ),
                    Confidence: conf,
                    StartSec: Math.Round(w.StartSec, 3),
                    EndSec: Math.Round(w.EndSec, 3),
                    Title: FormattableString.Invariant($"{label} head movement vs. own baseline"),
                    Explanation: FormattableString.Invariant(
                        $"Head angular motion {obs:0.0} deg/s vs. baseline median {medMotion:0.0} deg/s (robust z = {z:0.00})."),
                    Evidence:
                    [
                        new Evidence(
                            SegmentId: null,
                            Quote: null,
                            Metrics: new Dictionary<string, double>
                            {
                                ["observed"] = Math.Round(obs, 2),
                                ["baselineMedian"] = Math.Round(medMotion, 2),
                                ["baselineMad"] = Math.Round(madMotion, 2),
                                ["robustZ"] = Math.Round(z, 3),
                            }),
                    ],
                    RelatedCueIds: [],
                    Speaker: subjectSpeaker));
            }
        }

        // 3. Approximate gaze shift cues (sustained deviation >= GazeShiftDeg from baseline median gaze)
        DetectGazeShiftCues(samples, baselineStart, baselineEnd, settings.Thresholds.GazeShiftDeg, confidenceMultiplier, subjectSpeaker, cues);

        if (flags.Count == 0)
        {
            flags.Add(QualityFlag.Ok);
        }

        return new VisionCueDetectionResult(cues, baselineBlinksPerMin, baselineHeadMotion, flags, notes);
    }

    private static void DetectGazeShiftCues(
        IReadOnlyList<VisionSample> samples,
        double baselineStart,
        double baselineEnd,
        double gazeShiftDeg,
        double confidenceMultiplier,
        string? subjectSpeaker,
        List<Cue> cues)
    {
        List<VisionSample> blGazeSamples = samples
            .Where(s => s.TimeSec >= baselineStart && s.TimeSec <= baselineEnd && s.GazeX.HasValue && s.GazeY.HasValue)
            .ToList();
        if (blGazeSamples.Count < 5)
        {
            blGazeSamples = samples.Where(s => s.GazeX.HasValue && s.GazeY.HasValue).ToList();
        }

        if (blGazeSamples.Count < 5)
        {
            return;
        }

        double baseGazeX = RobustStats.Median(blGazeSamples.Select(s => s.GazeX!.Value).ToList());
        double baseGazeY = RobustStats.Median(blGazeSamples.Select(s => s.GazeY!.Value).ToList());
        double threshold = Math.Max(5.0, gazeShiftDeg);

        int runStart = -1;
        double peakDev = 0.0;
        double sumDx = 0.0;
        double sumDy = 0.0;
        int runCount = 0;

        void FlushRun(int endIdx)
        {
            if (runStart < 0 || runCount == 0)
            {
                runStart = -1;
                return;
            }

            double startSec = samples[runStart].TimeSec;
            double endSec = samples[endIdx].TimeSec;
            if ((endSec - startSec) >= MinGazeShiftDurationSec)
            {
                double meanDx = sumDx / runCount;
                double meanDy = sumDy / runCount;
                string dir = GazeEstimator.ClassifyDirection(meanDx, meanDy, threshold * 0.5);
                double ratio = peakDev / threshold;
                Severity sev = ratio >= 2.0 ? Severity.High : ratio >= 1.4 ? Severity.Medium : Severity.Low;
                double conf = Math.Round(Math.Clamp((0.50 + (0.12 * (ratio - 1.0))) * confidenceMultiplier, 0.35, 0.85), 3);

                cues.Add(new Cue(
                    Id: string.Empty,
                    Category: CueCategory.Gaze,
                    Source: CueSource.Vision,
                    Severity: sev,
                    Confidence: conf,
                    StartSec: Math.Round(startSec, 3),
                    EndSec: Math.Round(endSec, 3),
                    Title: FormattableString.Invariant($"Approximate gaze shift ({dir})"),
                    Explanation: FormattableString.Invariant(
                        $"Sustained approximate gaze shift ({dir}) of {peakDev:0.0} deg from subject's baseline gaze over {(endSec - startSec):0.1} s."),
                    Evidence:
                    [
                        new Evidence(
                            SegmentId: null,
                            Quote: null,
                            Metrics: new Dictionary<string, double>
                            {
                                ["peakDeviationDeg"] = Math.Round(peakDev, 2),
                                ["thresholdDeg"] = Math.Round(threshold, 2),
                                ["durationSec"] = Math.Round(endSec - startSec, 2),
                            }),
                    ],
                    RelatedCueIds: [],
                    Speaker: subjectSpeaker));
            }

            runStart = -1;
            peakDev = 0.0;
            sumDx = 0.0;
            sumDy = 0.0;
            runCount = 0;
        }

        for (int i = 0; i < samples.Count; i++)
        {
            VisionSample s = samples[i];
            if (!s.FaceFound || !s.GazeX.HasValue || !s.GazeY.HasValue)
            {
                if (runStart >= 0)
                {
                    FlushRun(i - 1);
                }

                continue;
            }

            double dx = s.GazeX.Value - baseGazeX;
            double dy = s.GazeY.Value - baseGazeY;
            double dev = Math.Sqrt((dx * dx) + (dy * dy));

            if (dev >= threshold)
            {
                if (runStart < 0)
                {
                    runStart = i;
                }

                if (dev > peakDev)
                {
                    peakDev = dev;
                }

                sumDx += dx;
                sumDy += dy;
                runCount++;
            }
            else if (runStart >= 0)
            {
                FlushRun(i - 1);
            }
        }

        if (runStart >= 0)
        {
            FlushRun(samples.Count - 1);
        }
    }

    private sealed record VisionWindow(
        double StartSec,
        double EndSec,
        double BlinksPerMin,
        double? HeadMotionDegPerSec);

    private static List<VisionWindow> BuildWindows(
        IReadOnlyList<VisionSample> samples,
        IReadOnlyList<BlinkEvent> blinks,
        double startTime,
        double endTime)
    {
        var windows = new List<VisionWindow>();

        for (double wStart = startTime; wStart + WindowSec <= endTime + 1e-6; wStart += HopSec)
        {
            double wEnd = wStart + WindowSec;
            int total = 0;
            int found = 0;
            double motionSum = 0.0;
            int motionCount = 0;

            for (int i = 0; i < samples.Count; i++)
            {
                VisionSample s = samples[i];
                if (s.TimeSec < wStart)
                {
                    continue;
                }

                if (s.TimeSec > wEnd)
                {
                    break;
                }

                total++;
                if (s.FaceFound)
                {
                    found++;
                    if (s.HeadMotionDeg.HasValue)
                    {
                        motionSum += s.HeadMotionDeg.Value;
                        motionCount++;
                    }
                }
            }

            if (total == 0 || ((double)found / total) < 0.5)
            {
                continue;
            }

            int blinkCount = 0;
            for (int b = 0; b < blinks.Count; b++)
            {
                double mid = (blinks[b].StartSec + blinks[b].EndSec) * 0.5;
                if (mid >= wStart && mid <= wEnd)
                {
                    blinkCount++;
                }
            }

            double blinksPerMin = blinkCount * (60.0 / WindowSec);
            double? motionDegPerSec = motionCount > 0 ? motionSum / WindowSec : null;
            windows.Add(new VisionWindow(wStart, wEnd, blinksPerMin, motionDegPerSec));
        }

        return windows;
    }
}
