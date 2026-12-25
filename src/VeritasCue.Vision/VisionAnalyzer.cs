using Microsoft.Extensions.Options;
using OpenCvSharp;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;

namespace VeritasCue.Vision;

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
            () => AnalyzeCore(videoPath, acousticBaseline, settings, progress, cancellationToken),
            cancellationToken);
    }

    private VisionAnalysis AnalyzeCore(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string yunetPath = _toolLocator.FindModel(_options.FaceDetectorModel);
        string lbfPath = _toolLocator.FindModel(_options.LandmarkModel);

        using var faceDetector = new FaceDetector(
            yunetPath,
            _options.ScoreThreshold,
            _options.NmsThreshold,
            _options.MaxDetectionDimension);
        using var landmarkDetector = new LandmarkDetector(lbfPath);
        var tracker = new SubjectFaceTracker();
        var sampler = new FrameSampler();

        var rawSamples = new List<VisionSample>();
        int faceFoundCount = 0;
        int multiFaceCount = 0;
        int uncertainCount = 0;
        HeadPose? previousPose = null;

        using var gray = new Mat();

        double effectiveFps = sampler.Sample(
            videoPath,
            _options.SampleFps,
            sampled =>
            {
                IReadOnlyList<DetectedFace> faces = faceDetector.Detect(sampled.Frame);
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
                    previousPose = null;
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
            progress,
            cancellationToken);

        double faceCoverage = rawSamples.Count > 0
            ? Math.Round((double)faceFoundCount / rawSamples.Count, 3)
            : 0.0;

        // Detect blinks and annotate IsBlink on samples.
        List<(double TimeSec, double? Ear)> earSeries = rawSamples.Select(s => (s.TimeSec, s.Ear)).ToList();
        IReadOnlyList<BlinkEvent> blinks = BlinkDetector.DetectBlinks(earSeries, effectiveFps);

        List<VisionSample> annotatedSamples = AnnotateBlinks(rawSamples, blinks);

        bool multipleFacesDetected = rawSamples.Count > 0 && ((double)multiFaceCount / rawSamples.Count) >= 0.05;
        bool subjectFaceUncertain = faceFoundCount > 0 && ((double)uncertainCount / faceFoundCount) >= 0.15;

        VisionCueDetectionResult detection = VisionCueDetector.Detect(
            annotatedSamples,
            blinks,
            faceCoverage,
            multipleFacesDetected,
            subjectFaceUncertain,
            acousticBaseline,
            settings);

        return new VisionAnalysis(
            SchemaVersion: VeritasJson.SchemaVersion,
            SampleFps: effectiveFps,
            Quality: detection.QualityFlags,
            FaceCoverage: faceCoverage,
            Samples: annotatedSamples,
            Cues: detection.Cues,
            BaselineBlinksPerMinute: detection.BaselineBlinksPerMinute,
            BaselineHeadMotionDegPerSec: detection.BaselineHeadMotionDegPerSec,
            QualityNotes: detection.QualityNotes);
    }

    private static List<VisionSample> AnnotateBlinks(
        List<VisionSample> samples,
        IReadOnlyList<BlinkEvent> blinks)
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
            while (bIdx < blinks.Count && blinks[bIdx].EndSec < s.TimeSec - 1e-6)
            {
                bIdx++;
            }

            bool isBlink = bIdx < blinks.Count &&
                           s.TimeSec >= blinks[bIdx].StartSec - 1e-6 &&
                           s.TimeSec <= blinks[bIdx].EndSec + 1e-6;
            result.Add(isBlink ? s with { IsBlink = true } : s);
        }

        return result;
    }
}
