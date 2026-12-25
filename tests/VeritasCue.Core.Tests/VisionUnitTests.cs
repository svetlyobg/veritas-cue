using FluentAssertions;
using OpenCvSharp;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class VisionUnitTests
{
    [Fact]
    public void BlinkDetector_ComputeEar_DistinguishesOpenAndClosedEyes()
    {
        Point2f[] openLandmarks = CreateSyntheticLandmarks(eyeOpenPx: 8f);
        Point2f[] closedLandmarks = CreateSyntheticLandmarks(eyeOpenPx: 1.5f);

        double? openEar = BlinkDetector.ComputeEar(openLandmarks);
        double? closedEar = BlinkDetector.ComputeEar(closedLandmarks);

        openEar.Should().HaveValue();
        openEar!.Value.Should().BeGreaterThan(0.25);

        closedEar.Should().HaveValue();
        closedEar!.Value.Should().BeLessThan(0.12);
    }

    [Fact]
    public void BlinkDetector_DetectBlinks_RequiresAtLeastTwoConsecutiveSamplesAndCounts150MsDipsAt16Fps()
    {
        // 16 fps stream (dt = 62.5 ms):
        // - single-sample dip at i = 10 -> must NOT count as a blink (minRun = 2)
        // - 150 ms dip (~3 samples: i = 32, 33, 34 -> 125-187.5 ms) -> counts as blink #1
        // - 150 ms dip (~3 samples: i = 80, 81, 82) -> counts as blink #2
        var samples = new List<(double TimeSec, double? Ear)>(160);
        for (int i = 0; i < 160; i++)
        {
            double t = Math.Round(i / 16.0, 3);
            bool isDip = i is 10 or 32 or 33 or 34 or 80 or 81 or 82;
            samples.Add((t, isDip ? 0.14 : 0.31));
        }

        IReadOnlyList<BlinkEvent> blinks = BlinkDetector.DetectBlinks(samples, sampleFps: 16.0);

        blinks.Should().HaveCount(2);
        blinks[0].StartSec.Should().BeApproximately(2.0, 0.02);
        blinks[0].EndSec.Should().BeApproximately(2.125, 0.02);
        blinks[1].StartSec.Should().BeApproximately(5.0, 0.02);
        blinks[1].EndSec.Should().BeApproximately(5.125, 0.02);
    }

    [Fact]
    public void BlinkDetector_AdaptiveThreshold_HandlesHighAndLowBaselineEarAndRejectsSlowDrift()
    {
        // High-EAR subject (open-eye ~0.34, blink dips to 0.23 -> missed by fixed 0.21, caught by adaptive ~0.26)
        var highSamples = new List<(double TimeSec, double? Ear)>(160);
        for (int i = 0; i < 160; i++)
        {
            double t = Math.Round(i / 16.0, 3);
            bool isDip = i is 32 or 33 or 34 or 96 or 97 or 98;
            highSamples.Add((t, isDip ? 0.23 : 0.34));
        }

        double highThreshold = BlinkDetector.ComputeAdaptiveThreshold(highSamples.Select(s => s.Ear!.Value).ToList());
        highThreshold.Should().BeApproximately(0.26, 0.005);
        BlinkDetector.DetectBlinks(highSamples, sampleFps: 16.0, earThreshold: highThreshold).Should().HaveCount(2);

        // Low-EAR / glasses subject (open-eye ~0.20, blink dips to 0.13)
        var lowSamples = new List<(double TimeSec, double? Ear)>(160);
        for (int i = 0; i < 160; i++)
        {
            double t = Math.Round(i / 16.0, 3);
            bool isDip = i is 32 or 33 or 34 or 96 or 97 or 98;
            lowSamples.Add((t, isDip ? 0.13 : 0.20));
        }

        double lowThreshold = BlinkDetector.ComputeAdaptiveThreshold(lowSamples.Select(s => s.Ear!.Value).ToList());
        lowThreshold.Should().BeApproximately(0.156, 0.005);
        BlinkDetector.DetectBlinks(lowSamples, sampleFps: 16.0, earThreshold: lowThreshold).Should().HaveCount(2);

        // Slow drift: EAR sits steadily at 0.22 (below 0.26 threshold, but 0% drop vs local 1 s rolling median) -> 0 blinks
        var driftSamples = new List<(double TimeSec, double? Ear)>(160);
        for (int i = 0; i < 160; i++)
        {
            double t = Math.Round(i / 16.0, 3);
            driftSamples.Add((t, 0.22));
        }

        BlinkDetector.DetectBlinks(driftSamples, sampleFps: 16.0, earThreshold: 0.26).Should().BeEmpty();
    }

    [Fact]
    public void VisionCueDetector_SmallFaceOrUnimodalEar_DisablesBlinkCuesWithQualityNote()
    {
        // Case 1: Small face (< MinFaceHeightForBlinkPx = 80 px)
        var smallFaceSamples = new List<VisionSample>(300);
        var blinks = new List<BlinkEvent>();
        for (int i = 0; i < 300; i++)
        {
            double t = Math.Round(i * 0.2, 3);
            double ear = (i % 15 == 0) ? 0.15 : 0.31;
            smallFaceSamples.Add(new VisionSample(
                TimeSec: t,
                FaceFound: true,
                Ear: ear,
                YawDeg: 0.0,
                PitchDeg: 0.0,
                RollDeg: 0.0,
                GazeX: 0.0,
                GazeY: 0.0,
                FaceBox: new FaceBox(200, 100, 50, 65),
                IsBlink: false,
                GazeDirection: "center",
                HeadMotionDeg: 0.3,
                FaceCount: 1));
        }

        for (double t = 2.0; t <= 58.0; t += 3.0)
        {
            blinks.Add(new BlinkEvent(t, t + 0.2, 0.15));
        }

        VisionCueDetectionResult smallFaceResult = VisionCueDetector.Detect(
            smallFaceSamples,
            blinks,
            faceCoverage: 1.0,
            multipleFacesDetected: false,
            subjectFaceUncertain: false,
            acousticBaseline: null,
            settings: DefaultSettings(),
            blinkSampleFps: 15.0);

        smallFaceResult.Cues.Should().NotContain(c => c.Category == CueCategory.Blink);
        smallFaceResult.BaselineBlinksPerMinute.Should().BeNull();
        smallFaceResult.QualityNotes.Should().Contain(VisionCueDetector.BlinkDisabledUnresolvableNote);

        // Case 2: Normal-sized face (140 px) but unimodal EAR distribution (no dips below threshold, 0 blinks)
        var unimodalSamples = smallFaceSamples
            .Select((s, idx) => s with
            {
                FaceBox = new FaceBox(200, 100, 105, 140),
                Ear = 0.38 + (((idx % 5) - 2) * 0.015),
            })
            .ToList();

        VisionCueDetectionResult unimodalResult = VisionCueDetector.Detect(
            unimodalSamples,
            blinks: [],
            faceCoverage: 1.0,
            multipleFacesDetected: true,
            subjectFaceUncertain: true,
            acousticBaseline: null,
            settings: DefaultSettings(),
            blinkSampleFps: 16.0);

        unimodalResult.Cues.Should().NotContain(c => c.Category == CueCategory.Blink);
        unimodalResult.BaselineBlinksPerMinute.Should().BeNull();
        unimodalResult.QualityNotes.Should().Contain(VisionCueDetector.BlinkDisabledUnresolvableNote);
    }

    [Fact]
    public void VisionCueDetector_FourFpsBlinkStream_DisablesBlinkCuesWithQualityNote()
    {
        // 60 s at 4 fps = 240 samples, with plenty of synthetic blink events passed in
        var samples = new List<VisionSample>(240);
        var blinks = new List<BlinkEvent>();

        for (int i = 0; i < 240; i++)
        {
            double t = Math.Round(i * 0.25, 3);
            double ear = (i % 20 == 0) ? 0.15 : 0.31 + ((i % 3) * 0.01);
            samples.Add(new VisionSample(
                TimeSec: t,
                FaceFound: true,
                Ear: ear,
                YawDeg: 0.0,
                PitchDeg: 0.0,
                RollDeg: 0.0,
                GazeX: 0.0,
                GazeY: 0.0,
                FaceBox: new FaceBox(200, 100, 140, 160),
                IsBlink: false,
                GazeDirection: "center",
                HeadMotionDeg: 0.3,
                FaceCount: 1));
        }

        for (double t = 35.0; t <= 43.0; t += 1.0)
        {
            blinks.Add(new BlinkEvent(t, t + 0.25, 0.14));
        }

        VisionCueDetectionResult result = VisionCueDetector.Detect(
            samples,
            blinks,
            faceCoverage: 1.0,
            multipleFacesDetected: false,
            subjectFaceUncertain: false,
            acousticBaseline: null,
            settings: DefaultSettings(),
            blinkSampleFps: 4.0);

        result.Cues.Should().NotContain(c => c.Category == CueCategory.Blink);
        result.BaselineBlinksPerMinute.Should().BeNull();
        result.QualityNotes.Should().Contain(VisionCueDetector.LowBlinkFpsNote);
    }

    [Fact]
    public void FaceDetector_IsValidFaceBox_RejectsTinyAndExtremeAspectBoxes()
    {
        FaceDetector.IsValidFaceBox(new FaceBox(100, 100, 35, 45)).Should().BeFalse();
        FaceDetector.IsValidFaceBox(new FaceBox(100, 100, 45, 30)).Should().BeFalse();
        FaceDetector.IsValidFaceBox(new FaceBox(100, 100, 160, 50)).Should().BeFalse();
        FaceDetector.IsValidFaceBox(new FaceBox(100, 100, 40, 120)).Should().BeFalse();
        FaceDetector.IsValidFaceBox(new FaceBox(100, 100, 90, 120)).Should().BeTrue();
    }

    [Fact]
    public void BlinkDetector_IsBaselineEarReliable_RejectsFlatOrOccludedEar()
    {
        double[] occluded = Enumerable.Repeat(0.17, 30).ToArray();
        double[] flat = Enumerable.Repeat(0.30, 30).ToArray();
        double[] healthy = Enumerable.Range(0, 30).Select(i => i % 10 == 0 ? 0.15 : 0.30 + ((i % 3) * 0.01)).ToArray();

        BlinkDetector.IsBaselineEarReliable(occluded).Should().BeFalse();
        BlinkDetector.IsBaselineEarReliable(flat).Should().BeFalse();
        BlinkDetector.IsBaselineEarReliable(healthy).Should().BeTrue();
    }

    [Fact]
    public void HeadPoseEstimator_FrontalCanonicalPoints_ProducesSmallAngles()
    {
        Point2f[] landmarks = CreateSyntheticLandmarks(eyeOpenPx: 8f);

        HeadPose? pose = HeadPoseEstimator.Estimate(landmarks, frameWidth: 640, frameHeight: 480);

        pose.Should().NotBeNull();
        Math.Abs(pose!.YawDeg).Should().BeLessThan(25.0);
        Math.Abs(pose.RollDeg).Should().BeLessThan(15.0);

        double delta = HeadPoseEstimator.ComputeAngularDeltaDeg(
            new HeadPose(0, 0, 0),
            new HeadPose(3, 4, 0));
        delta.Should().BeApproximately(5.0, 0.01);
    }

    [Fact]
    public void GazeEstimator_SyntheticEyeBlobs_DetectsLeftRightAndCenter()
    {
        Point2f[] landmarks = CreateSyntheticLandmarks(eyeOpenPx: 10f);

        using Mat leftFrame = DrawSyntheticEyeFrame(landmarks, blobShiftX: -7);
        using Mat rightFrame = DrawSyntheticEyeFrame(landmarks, blobShiftX: +7);
        using Mat centerFrame = DrawSyntheticEyeFrame(landmarks, blobShiftX: 0);

        var neutralPose = new HeadPose(0, 0, 0);
        GazeEstimate? left = GazeEstimator.Estimate(leftFrame, landmarks, neutralPose);
        GazeEstimate? right = GazeEstimator.Estimate(rightFrame, landmarks, neutralPose);
        GazeEstimate? center = GazeEstimator.Estimate(centerFrame, landmarks, neutralPose);

        left.Should().NotBeNull();
        right.Should().NotBeNull();
        center.Should().NotBeNull();

        left!.GazeXDeg.Should().BeLessThan(-5.0);
        right!.GazeXDeg.Should().BeGreaterThan(5.0);
        Math.Abs(center!.GazeXDeg).Should().BeLessThan(5.0);
        center.Direction.Should().Be("center");
    }

    [Fact]
    public void SubjectFaceTracker_MarksUncertaintyWhenTwoComparableFacesPresent()
    {
        var tracker = new SubjectFaceTracker();

        var centerFace = MakeDetectedFace(240, 140, 160, 180);
        var smallCornerFace = MakeDetectedFace(10, 10, 50, 55);
        var peerFace = MakeDetectedFace(320, 140, 155, 175);

        SubjectFaceSelection certain = tracker.Select([centerFace, smallCornerFace], 640, 480);
        certain.Subject.Should().Be(centerFace);
        certain.FaceCount.Should().Be(2);
        certain.IsUncertain.Should().BeFalse();

        SubjectFaceSelection uncertain = tracker.Select([centerFace, peerFace], 640, 480);
        uncertain.Subject.Should().NotBeNull();
        uncertain.FaceCount.Should().Be(2);
        uncertain.IsUncertain.Should().BeTrue();
    }

    [Fact]
    public void VisionCueDetector_LowFaceCoverage_EmitsNoCuesAndQualityNote()
    {
        var samples = Enumerable.Range(0, 100)
            .Select(i => new VisionSample(i * 0.2, FaceFound: i < 30, Ear: null, YawDeg: null, PitchDeg: null, RollDeg: null, GazeX: null, GazeY: null))
            .ToList();

        VisionCueDetectionResult result = VisionCueDetector.Detect(
            samples,
            blinks: [],
            faceCoverage: 0.30,
            multipleFacesDetected: false,
            subjectFaceUncertain: false,
            acousticBaseline: null,
            settings: DefaultSettings());

        result.Cues.Should().BeEmpty();
        result.QualityFlags.Should().Contain(QualityFlag.NoFace);
        result.QualityNotes.Should().Contain(VisionCueDetector.InsufficientFaceNote);
    }

    [Fact]
    public void VisionCueDetector_DetectsBlinkHeadMotionAndGazeCues_WithNeutralWordingAndUncertaintyPenalty()
    {
        // 60 s at 5 fps = 300 samples
        var samples = new List<VisionSample>(300);
        var blinks = new List<BlinkEvent>();

        for (int i = 0; i < 300; i++)
        {
            double t = Math.Round(i * 0.2, 3);
            bool inHighMotionWindow = t is >= 35.0 and <= 45.0;
            bool inGazeShiftWindow = t is >= 48.0 and <= 52.0;

            double ear = (i % 20 == 0) ? 0.16 : 0.31 + ((i % 3) * 0.01);
            double motion = inHighMotionWindow ? 8.5 : 0.4;
            double gazeX = inGazeShiftWindow ? 24.0 : 0.5;
            double gazeY = 0.0;

            samples.Add(new VisionSample(
                TimeSec: t,
                FaceFound: true,
                Ear: ear,
                YawDeg: inGazeShiftWindow ? 22.0 : 0.0,
                PitchDeg: 0.0,
                RollDeg: 0.0,
                GazeX: gazeX,
                GazeY: gazeY,
                FaceBox: new FaceBox(200, 100, 140, 160),
                IsBlink: false,
                GazeDirection: inGazeShiftWindow ? "right" : "center",
                HeadMotionDeg: motion,
                FaceCount: 1));
        }

        // Baseline (0..30s): ~1 blink every 5s (~12/min); Spike (35..45s): 7 blinks in 10s (42/min)
        for (double t = 2.0; t <= 28.0; t += 5.0)
        {
            blinks.Add(new BlinkEvent(t, t + 0.2, 0.15));
        }

        for (double t = 36.0; t <= 43.0; t += 1.0)
        {
            blinks.Add(new BlinkEvent(t, t + 0.2, 0.15));
        }

        AnalysisSettings settings = DefaultSettings();
        VisionCueDetectionResult certain = VisionCueDetector.Detect(
            samples,
            blinks,
            faceCoverage: 1.0,
            multipleFacesDetected: false,
            subjectFaceUncertain: false,
            acousticBaseline: null,
            settings: settings);

        certain.Cues.Should().Contain(c => c.Category == CueCategory.Blink);
        certain.Cues.Should().Contain(c => c.Category == CueCategory.HeadMovement);
        certain.Cues.Should().Contain(c => c.Category == CueCategory.Gaze);

        // §8 compliance check: no prohibited wording anywhere in titles or explanations.
        string[] forbidden = ["lie", "lying", "deception", "guilty", "nervous", "pupil", "pulse", "rppg", "emotion"];
        foreach (Cue cue in certain.Cues)
        {
            string combined = $"{cue.Title} {cue.Explanation}".ToLowerInvariant();
            foreach (string word in forbidden)
            {
                combined.Should().NotContain(word);
            }
        }

        VisionCueDetectionResult uncertain = VisionCueDetector.Detect(
            samples,
            blinks,
            faceCoverage: 1.0,
            multipleFacesDetected: true,
            subjectFaceUncertain: true,
            acousticBaseline: null,
            settings: settings);

        uncertain.QualityFlags.Should().Contain(QualityFlag.MultipleFaces);
        uncertain.QualityFlags.Should().Contain(QualityFlag.SubjectUncertain);
        uncertain.QualityNotes.Should().Contain(VisionCueDetector.UncertainSubjectFaceNote);

        Cue certainBlink = certain.Cues.First(c => c.Category == CueCategory.Blink);
        Cue uncertainBlink = uncertain.Cues.First(c => c.Category == CueCategory.Blink);
        uncertainBlink.Confidence.Should().BeLessThan(certainBlink.Confidence);
    }

    [Fact]
    public void FrameSampler_SyntheticVideo_SamplesAdaptivelyUsingPosMsec()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vcue-vision-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string videoPath = Path.Combine(tempDir, "synthetic.avi");

        try
        {
            using (var writer = new VideoWriter(videoPath, FourCC.MJPG, 15.0, new Size(320, 240)))
            {
                writer.IsOpened().Should().BeTrue();
                using var frame = new Mat(240, 320, MatType.CV_8UC3, new Scalar(30, 30, 30));
                for (int i = 0; i < 30; i++)
                {
                    Cv2.Circle(frame, new Point(160, 120), 40, new Scalar(200, 180, 160), -1);
                    writer.Write(frame);
                }
            }

            var sampler = new FrameSampler();
            var timestamps = new List<double>();
            double effFps = sampler.Sample(videoPath, targetFps: 5.0, f => timestamps.Add(f.TimeSec));

            effFps.Should().BeApproximately(5.0, 0.5);
            timestamps.Should().HaveCountGreaterThanOrEqualTo(5);
            timestamps.Should().HaveCountLessThanOrEqualTo(14);
            timestamps.Should().BeInAscendingOrder();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void FrameSampler_SixteenFpsSource_ReportsActual4FpsSampleRateAnd16FpsBlinkRate()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vcue-vision-16fps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string videoPath = Path.Combine(tempDir, "synthetic-16fps.avi");

        try
        {
            using (var writer = new VideoWriter(videoPath, FourCC.MJPG, 16.0, new Size(320, 240)))
            {
                writer.IsOpened().Should().BeTrue();
                using var frame = new Mat(240, 320, MatType.CV_8UC3, new Scalar(30, 30, 30));
                for (int i = 0; i < 48; i++)
                {
                    writer.Write(frame);
                }
            }

            var sampler = new FrameSampler();
            int fullCalls = 0;
            int blinkCalls = 0;
            FrameSamplingSummary summary = sampler.SampleDualRate(
                videoPath,
                targetSampleFps: 5.0,
                targetBlinkFps: 15.0,
                onFullFrame: _ => fullCalls++,
                shouldDecodeBlinkFrame: () => true,
                onBlinkFrame: _ => blinkCalls++);

            summary.EffectiveSampleFps.Should().BeApproximately(4.0, 0.3);
            summary.EffectiveBlinkFps.Should().BeApproximately(16.0, 0.5);
            fullCalls.Should().Be(12);
            (fullCalls + blinkCalls).Should().Be(48);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void JobStore_VisionStageHash_InvalidatesOnlyVisionAndFusion()
    {
        AnalysisSettings s1 = DefaultSettings() with { EnableVision = false };
        AnalysisSettings s2 = s1 with { EnableVision = true };

        string ac1 = JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, s1);
        string ac2 = JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, s2);
        string vis1 = JobStore.ComputeStageSettingsHash(PipelineStage.Vision, s1);
        string vis2 = JobStore.ComputeStageSettingsHash(PipelineStage.Vision, s2);
        string visFps = JobStore.ComputeStageSettingsHash(PipelineStage.Vision, s2, new StageHashContext(VisionSampleFps: 10.0));
        string fus1 = JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, s1);
        string fus2 = JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, s2);

        ac1.Should().Be(ac2);
        vis1.Should().NotBe(vis2);
        vis2.Should().NotBe(visFps);
        fus1.Should().NotBe(fus2);
    }

    [Fact]
    public void CueFusionService_FaceLane_ShownOnlyWhenFaceCoverageAtLeastHalf()
    {
        var lowCoverage = new VisionAnalysis("1.0", 5.0, [QualityFlag.NoFace], 0.45, [], []);
        var highCoverage = new VisionAnalysis("1.0", 5.0, [QualityFlag.Ok], 0.85, [], []);

        IReadOnlyList<TimelineLane> lanesLow = CueFusionService.BuildLanes([], lowCoverage);
        IReadOnlyList<TimelineLane> lanesHigh = CueFusionService.BuildLanes([], highCoverage);

        lanesLow.Should().NotContain(l => l.Name == "Face");
        lanesHigh.Should().Contain(l => l.Name == "Face");
    }

    private static AnalysisSettings DefaultSettings() => new(
        LanguageMode.AutoCodeSwitch,
        "ggml-large-v3-turbo-q5_0.bin",
        Denoise: false,
        EnableVision: true,
        EnableLlm: false,
        BaselineSec: 30.0,
        SubjectRanges: null,
        Llm: null,
        Thresholds: new Thresholds());

    private static DetectedFace MakeDetectedFace(double x, double y, double w, double h) => new(
        new FaceBox(x, y, w, h),
        0.95f,
        new Point2f((float)(x + (w * 0.35)), (float)(y + (h * 0.35))),
        new Point2f((float)(x + (w * 0.65)), (float)(y + (h * 0.35))),
        new Point2f((float)(x + (w * 0.50)), (float)(y + (h * 0.55))),
        new Point2f((float)(x + (w * 0.38)), (float)(y + (h * 0.75))),
        new Point2f((float)(x + (w * 0.62)), (float)(y + (h * 0.75))));

    private static Point2f[] CreateSyntheticLandmarks(float eyeOpenPx)
    {
        var pts = new Point2f[68];
        float halfH = eyeOpenPx * 0.5f;

        // Canonical 6 points for SolvePnP (frontal face centered at 320, 240)
        pts[30] = new Point2f(320f, 240f); // Nose tip
        pts[8] = new Point2f(320f, 340f);  // Chin
        pts[48] = new Point2f(275f, 290f); // Left mouth corner
        pts[54] = new Point2f(365f, 290f); // Right mouth corner

        // Left eye (36..41), width = 30px
        pts[36] = new Point2f(255f, 195f);
        pts[37] = new Point2f(265f, 195f - halfH);
        pts[38] = new Point2f(275f, 195f - halfH);
        pts[39] = new Point2f(285f, 195f);
        pts[40] = new Point2f(275f, 195f + halfH);
        pts[41] = new Point2f(265f, 195f + halfH);

        // Right eye (42..47), width = 30px
        pts[42] = new Point2f(355f, 195f);
        pts[43] = new Point2f(365f, 195f - halfH);
        pts[44] = new Point2f(375f, 195f - halfH);
        pts[45] = new Point2f(385f, 195f);
        pts[46] = new Point2f(375f, 195f + halfH);
        pts[47] = new Point2f(365f, 195f + halfH);

        return pts;
    }

    private static Mat DrawSyntheticEyeFrame(Point2f[] landmarks, int blobShiftX)
    {
        var gray = new Mat(480, 640, MatType.CV_8UC1, new Scalar(220));
        int leftCenterX = (int)((landmarks[36].X + landmarks[39].X) * 0.5f) + blobShiftX;
        int leftCenterY = (int)landmarks[36].Y;
        int rightCenterX = (int)((landmarks[42].X + landmarks[45].X) * 0.5f) + blobShiftX;
        int rightCenterY = (int)landmarks[42].Y;

        Cv2.Circle(gray, new Point(leftCenterX, leftCenterY), 4, new Scalar(20), -1);
        Cv2.Circle(gray, new Point(rightCenterX, rightCenterY), 4, new Scalar(20), -1);
        return gray;
    }
}
