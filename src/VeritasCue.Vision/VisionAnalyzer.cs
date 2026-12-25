using System.Diagnostics;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;

namespace VeritasCue.Vision;

public sealed record VisionBenchmarkResult(
    VisionAnalysis Analysis,
    double DurationSec,
    int Width,
    int Height,
    double SourceFps,
    double EffectiveSampleFps,
    double EffectiveBlinkFps,
    int SampledFrames,
    int BlinkSamples,
    int BlinkEventsCount,
    int Faces0Count,
    int Faces1Count,
    int Faces2Count,
    int Faces3PlusCount,
    double? MedianFaceWidthPx,
    double? MedianFaceHeightPx,
    double? SubjectMedianFaceHeightPx,
    double? MedianDetectionScore,
    double? EarMedian,
    double? EarP5,
    double? EarP95,
    double? EarMin,
    double? EarMad,
    double? AdaptiveEarThreshold,
    double FaceVisibleSec,
    double? BlinksPerMin,
    double ElapsedSec,
    double Rtf);

/// <summary>
/// Orchestrates video frame sampling, YuNet face detection, FacemarkLBF 68-point landmarks,
/// EAR/blink detection, SolvePnP head pose, approximate gaze, and baseline-relative vision cues.
/// Runs on a background thread so UI responsiveness is never blocked.
/// </summary>
public sealed class VisionAnalyzer : IVisionAnalyzer
{
    private readonly IToolLocator _toolLocator;
    private readonly VisionOptions _options;

    public VisionAnalyzer(IToolLocator toolLocator, IOptions<VisionOptions>? options = null)
    {
        _toolLocator = toolLocator ?? throw new ArgumentNullException(nameof(toolLocator));
        _options = options?.Value ?? new VisionOptions();
    }

    public Task<VisionAnalysis> AnalyzeAsync(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(
            () => AnalyzeCore(videoPath, acousticBaseline, settings, progress, cancellationToken).Analysis,
            cancellationToken);
    }

    public Task<VisionBenchmarkResult> AnalyzeWithBenchmarkAsync(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(
            () => AnalyzeCore(videoPath, acousticBaseline, settings, progress, cancellationToken),
            cancellationToken);
    }

    private VisionBenchmarkResult AnalyzeCore(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        string yunetPath = _toolLocator.FindModel(_options.FaceDetectorModel);
        string lbfPath = _toolLocator.FindModel(_options.LandmarkModel);

        using var faceDetector = new FaceDetector(
            yunetPath,
            _options.ScoreThreshold,
            _options.NmsThreshold,
            _options.MaxDetectionDimension,
            _options.MinFaceSizePx);
        using var landmarkDetector = new LandmarkDetector(lbfPath);
        var tracker = new SubjectFaceTracker();
        var sampler = new FrameSampler();

        var rawSamples = new List<VisionSample>();
        var denseEarSeries = new List<(double TimeSec, double? Ear)>();
        var detectionScores = new List<double>();
        var faceWidths = new List<double>();
        var faceHeights = new List<double>();
        int faceFoundCount = 0;
        int multiFaceCount = 0;
        int uncertainCount = 0;
        int faces0 = 0;
        int faces1 = 0;
        int faces2 = 0;
        int faces3Plus = 0;
        FaceBox? trackedSubjectBox = null;
        HeadPose? previousPose = null;

        using var gray = new Mat();

        FrameSamplingSummary summary = sampler.SampleDualRate(
            videoPath,
            targetSampleFps: _options.SampleFps,
            targetBlinkFps: _options.BlinkSampleFps,
            onFullFrame: sampled =>
            {
                IReadOnlyList<DetectedFace> faces = faceDetector.Detect(sampled.Frame);
                foreach (DetectedFace f in faces)
                {
                    detectionScores.Add(f.Confidence);
                    faceWidths.Add(f.Box.Width);
                    faceHeights.Add(f.Box.Height);
                }

                switch (faces.Count)
                {
                    case 0:
                        faces0++;
                        break;
                    case 1:
                        faces1++;
                        break;
                    case 2:
                        faces2++;
                        break;
                    default:
                        faces3Plus++;
                        break;
                }

                SubjectFaceSelection selection = tracker.Select(faces, sampled.FrameWidth, sampled.FrameHeight);

                if (selection.FaceCount > 1)
                {
                    multiFaceCount++;
                }

                if (selection.IsUncertain)
                {
                    uncertainCount++;
                }

                if (selection.Subject is null)
                {
                    trackedSubjectBox = null;
                    previousPose = null;
                    denseEarSeries.Add((sampled.TimeSec, null));
                    rawSamples.Add(new VisionSample(
                        TimeSec: sampled.TimeSec,
                        FaceFound: false,
                        Ear: null,
                        YawDeg: null,
                        PitchDeg: null,
                        RollDeg: null,
                        GazeX: null,
                        GazeY: null,
                        FaceBox: null,
                        IsBlink: false,
                        GazeDirection: null,
                        HeadMotionDeg: null,
                        FaceCount: 0));
                    return;
                }

                trackedSubjectBox = selection.Subject.Box;
                faceFoundCount++;
                Cv2.CvtColor(sampled.Frame, gray, ColorConversionCodes.BGR2GRAY);
                Point2f[]? landmarks = landmarkDetector.Detect(gray, selection.Subject.Box);

                double? ear = null;
                HeadPose? pose = null;
                GazeEstimate? gaze = null;
                double? headMotion = null;

                if (landmarks is not null)
                {
                    ear = BlinkDetector.ComputeEar(landmarks);
                    pose = HeadPoseEstimator.Estimate(landmarks, sampled.FrameWidth, sampled.FrameHeight);
                    gaze = GazeEstimator.Estimate(gray, landmarks, pose);
                    if (pose is not null && previousPose is not null)
                    {
                        headMotion = HeadPoseEstimator.ComputeAngularDeltaDeg(previousPose, pose);
                    }

                    previousPose = pose;
                }
                else
                {
                    previousPose = null;
                }

                denseEarSeries.Add((sampled.TimeSec, ear));
                rawSamples.Add(new VisionSample(
                    TimeSec: sampled.TimeSec,
                    FaceFound: true,
                    Ear: ear,
                    YawDeg: pose?.YawDeg,
                    PitchDeg: pose?.PitchDeg,
                    RollDeg: pose?.RollDeg,
                    GazeX: gaze?.GazeXDeg,
                    GazeY: gaze?.GazeYDeg,
                    FaceBox: selection.Subject.Box,
                    IsBlink: false,
                    GazeDirection: gaze?.Direction,
                    HeadMotionDeg: headMotion,
                    FaceCount: selection.FaceCount));
            },
            shouldDecodeBlinkFrame: () => trackedSubjectBox is not null,
            onBlinkFrame: sampled =>
            {
                if (trackedSubjectBox is null)
                {
                    return;
                }

                Point2f[]? landmarks = landmarkDetector.DetectFromBgr(sampled.Frame, trackedSubjectBox);
                double? ear = landmarks is not null ? BlinkDetector.ComputeEar(landmarks) : null;
                denseEarSeries.Add((sampled.TimeSec, ear));
            },
            progress: progress,
            cancellationToken: cancellationToken,
            isFaceCurrentlyVisible: () => trackedSubjectBox is not null,
            idleSampleFps: _options.IdleSampleFps,
            noFaceIdleThresholdSec: _options.NoFaceIdleThresholdSec);

        double faceCoverage = ComputeTimeWeightedFaceCoverage(rawSamples, summary.DurationSec);

        // Compute per-subject adaptive EAR threshold from baseline (or all subject) EAR samples.
        double startTime = rawSamples.Count > 0 ? rawSamples[0].TimeSec : 0.0;
        double baselineStart = acousticBaseline?.WindowStartSec ?? startTime;
        double baselineEnd = acousticBaseline?.WindowEndSec ?? (startTime + Math.Max(15.0, settings.BaselineSec));

        List<double> subjectEars = denseEarSeries
            .Where(s => s.Ear.HasValue)
            .Select(s => s.Ear!.Value)
            .ToList();
        List<double> baselineEars = denseEarSeries
            .Where(s => s.TimeSec >= baselineStart && s.TimeSec <= baselineEnd && s.Ear.HasValue)
            .Select(s => s.Ear!.Value)
            .ToList();
        if (baselineEars.Count < 10)
        {
            baselineEars = subjectEars;
        }

        double? adaptiveEarThreshold = subjectEars.Count >= 10
            ? BlinkDetector.ComputeAdaptiveThreshold(baselineEars)
            : null;

        // Detect blinks on the dense EAR stream using the per-subject adaptive threshold + local 1 s drop ratio.
        IReadOnlyList<BlinkEvent> blinks = summary.EffectiveBlinkFps >= VisionCueDetector.MinBlinkSampleFps && adaptiveEarThreshold.HasValue
            ? BlinkDetector.DetectBlinks(denseEarSeries, summary.EffectiveBlinkFps, adaptiveEarThreshold.Value)
            : [];

        bool multipleFacesDetected = rawSamples.Count > 0 && ((double)multiFaceCount / rawSamples.Count) >= 0.05;
        bool subjectFaceUncertain = faceFoundCount > 0 && ((double)uncertainCount / faceFoundCount) >= 0.15;

        VisionCueDetectionResult detection = VisionCueDetector.Detect(
            rawSamples,
            blinks,
            faceCoverage,
            multipleFacesDetected,
            subjectFaceUncertain,
            acousticBaseline,
            settings,
            blinkSampleFps: summary.EffectiveBlinkFps,
            denseEarSamples: denseEarSeries,
            adaptiveEarThreshold: adaptiveEarThreshold);

        double halfSampleStepSec = summary.EffectiveSampleFps > 0.1
            ? 0.5 / summary.EffectiveSampleFps
            : 0.125;
        List<VisionSample> annotatedSamples = detection.BaselineBlinksPerMinute.HasValue
            ? AnnotateBlinks(rawSamples, blinks, halfSampleStepSec)
            : rawSamples;

        var analysis = new VisionAnalysis(
            SchemaVersion: VeritasJson.SchemaVersion,
            SampleFps: summary.EffectiveSampleFps,
            Quality: detection.QualityFlags,
            FaceCoverage: faceCoverage,
            Samples: annotatedSamples,
            Cues: detection.Cues,
            BaselineBlinksPerMinute: detection.BaselineBlinksPerMinute,
            BaselineHeadMotionDegPerSec: detection.BaselineHeadMotionDegPerSec,
            QualityNotes: detection.QualityNotes,
            BlinkSampleFps: summary.EffectiveBlinkFps);

        sw.Stop();
        double elapsedSec = sw.Elapsed.TotalSeconds;
        double rtf = summary.DurationSec > 0.1 ? elapsedSec / summary.DurationSec : 0.0;

        List<double> subjectFaceHeights = annotatedSamples
            .Where(s => s.FaceFound && s.FaceBox is not null)
            .Select(s => s.FaceBox!.Height)
            .ToList();
        double? earMedian = subjectEars.Count > 0 ? Math.Round(RobustStats.Median(subjectEars), 4) : null;
        double? earP5 = subjectEars.Count > 0 ? Math.Round(RobustStats.Percentile(subjectEars, 5), 4) : null;
        double? earP95 = subjectEars.Count > 0 ? Math.Round(RobustStats.Percentile(subjectEars, 95), 4) : null;
        double? earMin = subjectEars.Count > 0 ? Math.Round(subjectEars.Min(), 4) : null;
        double? earMad = earMedian.HasValue ? Math.Round(RobustStats.Mad(subjectEars, earMedian.Value), 4) : null;
        double faceVisibleSec = summary.DurationSec * faceCoverage;
        double? blinksPerMin = faceVisibleSec >= 1.0 ? Math.Round(blinks.Count / (faceVisibleSec / 60.0), 2) : null;

        return new VisionBenchmarkResult(
            Analysis: analysis,
            DurationSec: summary.DurationSec,
            Width: summary.Width,
            Height: summary.Height,
            SourceFps: summary.SourceFps,
            EffectiveSampleFps: summary.EffectiveSampleFps,
            EffectiveBlinkFps: summary.EffectiveBlinkFps,
            SampledFrames: rawSamples.Count,
            BlinkSamples: subjectEars.Count,
            BlinkEventsCount: blinks.Count,
            Faces0Count: faces0,
            Faces1Count: faces1,
            Faces2Count: faces2,
            Faces3PlusCount: faces3Plus,
            MedianFaceWidthPx: faceWidths.Count > 0 ? Math.Round(RobustStats.Median(faceWidths), 1) : null,
            MedianFaceHeightPx: faceHeights.Count > 0 ? Math.Round(RobustStats.Median(faceHeights), 1) : null,
            SubjectMedianFaceHeightPx: subjectFaceHeights.Count > 0 ? Math.Round(RobustStats.Median(subjectFaceHeights), 1) : null,
            MedianDetectionScore: detectionScores.Count > 0 ? Math.Round(RobustStats.Median(detectionScores), 3) : null,
            EarMedian: earMedian,
            EarP5: earP5,
            EarP95: earP95,
            EarMin: earMin,
            EarMad: earMad,
            AdaptiveEarThreshold: adaptiveEarThreshold,
            FaceVisibleSec: Math.Round(faceVisibleSec, 2),
            BlinksPerMin: blinksPerMin,
            ElapsedSec: Math.Round(elapsedSec, 2),
            Rtf: Math.Round(rtf, 4));
    }

    public static double ComputeTimeWeightedFaceCoverage(IReadOnlyList<VisionSample> samples, double totalDurationSec)
    {
        if (samples.Count == 0)
        {
            return 0.0;
        }

        if (samples.Count == 1)
        {
            return samples[0].FaceFound ? 1.0 : 0.0;
        }

        double visibleSec = 0.0;
        double coveredSec = 0.0;
        for (int i = 0; i < samples.Count; i++)
        {
            double dt = i + 1 < samples.Count
                ? Math.Max(0.0, samples[i + 1].TimeSec - samples[i].TimeSec)
                : Math.Max(0.0, totalDurationSec > samples[i].TimeSec
                    ? totalDurationSec - samples[i].TimeSec
                    : (samples[i].TimeSec - samples[i - 1].TimeSec));

            if (dt <= 0.0)
            {
                dt = 0.001;
            }

            coveredSec += dt;
            if (samples[i].FaceFound)
            {
                visibleSec += dt;
            }
        }

        return coveredSec > 0.0
            ? Math.Round(Math.Clamp(visibleSec / coveredSec, 0.0, 1.0), 3)
            : 0.0;
    }

    private static List<VisionSample> AnnotateBlinks(
        List<VisionSample> samples,
        IReadOnlyList<BlinkEvent> blinks,
        double halfStepSec)
    {
        if (blinks.Count == 0)
        {
            return samples;
        }

        var result = new List<VisionSample>(samples.Count);
        int bIdx = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            VisionSample s = samples[i];
            while (bIdx < blinks.Count && blinks[bIdx].EndSec < s.TimeSec - halfStepSec - 1e-6)
            {
                bIdx++;
            }

            bool isBlink = bIdx < blinks.Count &&
                           blinks[bIdx].StartSec <= s.TimeSec + halfStepSec + 1e-6 &&
                           blinks[bIdx].EndSec >= s.TimeSec - halfStepSec - 1e-6;
            result.Add(isBlink ? s with { IsBlink = true } : s);
        }

        return result;
    }
}
