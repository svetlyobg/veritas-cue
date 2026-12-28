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
    double Rtf,
    int FaceTrackCount = 0,
    IReadOnlyList<FaceSpeakerLink>? FaceSpeakerLinks = null);

/// <summary>
/// Orchestrates video frame sampling, YuNet face detection, FacemarkLBF 68-point landmarks,
/// EAR/blink detection, SolvePnP head pose, approximate gaze, and baseline-relative vision cues.
/// Runs on a background thread so UI responsiveness is never blocked.
/// </summary>
public sealed class VisionAnalyzer : IVisionAnalyzer
{
    /// <summary>Below this share of linked face frames the subject stays marked as uncertain.</summary>
    public const double MinLinkedShareForCertainSubject = 0.80;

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
        CancellationToken cancellationToken = default,
        IReadOnlyList<SpeakerTurn>? speakerTurns = null,
        string? subjectSpeaker = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(
            () => AnalyzeCore(videoPath, acousticBaseline, settings, progress, cancellationToken, speakerTurns, subjectSpeaker).Analysis,
            cancellationToken);
    }

    public Task<VisionBenchmarkResult> AnalyzeWithBenchmarkAsync(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<SpeakerTurn>? speakerTurns = null,
        string? subjectSpeaker = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(
            () => AnalyzeCore(videoPath, acousticBaseline, settings, progress, cancellationToken, speakerTurns, subjectSpeaker),
            cancellationToken);
    }

    private VisionBenchmarkResult AnalyzeCore(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        IReadOnlyList<SpeakerTurn>? speakerTurns,
        string? subjectSpeaker)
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
        bool enableMultiFaceTracking = speakerTurns is { Count: > 0 };
        var multiTracker = enableMultiFaceTracking ? new MultiFaceTracker() : null;
        var sampler = new FrameSampler();

        var rawSamples = new List<VisionSample>();
        var frameMeta = new List<(double TimeSec, int FaceCount)>();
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
        IReadOnlyList<(string TrackId, FaceBox LandmarkBox)> activeTracks = [];

        void RecordDense(string trackId, double timeSec, Point2f[]? lm) =>
            multiTracker!.RecordDenseSample(
                trackId,
                new DenseFaceSample(
                    timeSec,
                    FaceSpeakerLinker.ComputeInnerLipAperture(lm),
                    lm is not null ? BlinkDetector.ComputeEar(lm) : null));

        var cutDetector = new ShotCutDetector();
        var shotCuts = new List<double>();

        // Nothing learned about positions in the previous shot applies to the next one.
        void HandleShotCut(SampledFrame sampled)
        {
            if (!cutDetector.IsCut(sampled.Frame))
            {
                return;
            }

            shotCuts.Add(sampled.TimeSec);
            tracker.Reset();
            multiTracker?.EndAllTracks();
            trackedSubjectBox = null;
            previousPose = null;
            activeTracks = [];
        }

        using var gray = new Mat();

        FrameSamplingSummary summary = sampler.SampleDualRate(
            videoPath,
            targetSampleFps: _options.SampleFps,
            targetBlinkFps: _options.BlinkSampleFps,
            onFullFrame: sampled =>
            {
                HandleShotCut(sampled);
                IReadOnlyList<DetectedFace> faces = faceDetector.Detect(sampled.Frame);
                frameMeta.Add((sampled.TimeSec, faces.Count));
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
                    activeTracks = [];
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

                if (multiTracker is not null)
                {
                    IReadOnlyList<(string TrackId, DetectedFace Face)> matched = multiTracker.MatchFrame(faces, sampled.TimeSec);
                    foreach ((string trackId, DetectedFace face) in matched)
                    {
                        bool isHeuristicSubject = ReferenceEquals(face, selection.Subject);
                        Point2f[]? faceLm = isHeuristicSubject ? landmarks : landmarkDetector.Detect(gray, face.Box);
                        double? faceEar = isHeuristicSubject ? ear : (faceLm is not null ? BlinkDetector.ComputeEar(faceLm) : null);
                        HeadPose? facePose = isHeuristicSubject ? pose : (faceLm is not null ? HeadPoseEstimator.Estimate(faceLm, sampled.FrameWidth, sampled.FrameHeight) : null);
                        GazeEstimate? faceGaze = isHeuristicSubject ? gaze : (faceLm is not null ? GazeEstimator.Estimate(gray, faceLm, facePose) : null);
                        HeadPose? prevTrackPose = multiTracker.GetPreviousPose(trackId);
                        double? faceMotion = facePose is not null && prevTrackPose is not null
                            ? HeadPoseEstimator.ComputeAngularDeltaDeg(prevTrackPose, facePose)
                            : null;
                        double? lipAperture = FaceSpeakerLinker.ComputeInnerLipAperture(faceLm);

                        multiTracker.RecordObservation(
                            trackId,
                            new FaceTrackObservation(
                                TimeSec: sampled.TimeSec,
                                Box: face.Box,
                                Ear: faceEar,
                                YawDeg: facePose?.YawDeg,
                                PitchDeg: facePose?.PitchDeg,
                                RollDeg: facePose?.RollDeg,
                                GazeX: faceGaze?.GazeXDeg,
                                GazeY: faceGaze?.GazeYDeg,
                                GazeDirection: faceGaze?.Direction,
                                HeadMotionDeg: faceMotion,
                                InnerLipAperture: lipAperture,
                                FrameFaceCount: faces.Count),
                            facePose);
                    }

                    activeTracks = multiTracker.GetTracksSeenAt(sampled.TimeSec);
                    foreach ((string trackId, FaceBox box) in activeTracks)
                    {
                        RecordDense(trackId, sampled.TimeSec, landmarkDetector.Detect(gray, box));
                    }
                }
            },
            shouldDecodeBlinkFrame: () => trackedSubjectBox is not null,
            onBlinkFrame: sampled =>
            {
                HandleShotCut(sampled);
                if (trackedSubjectBox is null)
                {
                    return;
                }

                Point2f[]? landmarks = landmarkDetector.DetectFromBgr(sampled.Frame, trackedSubjectBox);
                double? ear = landmarks is not null ? BlinkDetector.ComputeEar(landmarks) : null;
                denseEarSeries.Add((sampled.TimeSec, ear));

                foreach ((string trackId, FaceBox box) in activeTracks)
                {
                    RecordDense(trackId, sampled.TimeSec, landmarkDetector.DetectFromBgr(sampled.Frame, box));
                }
            },
            progress: progress,
            cancellationToken: cancellationToken,
            isFaceCurrentlyVisible: () => trackedSubjectBox is not null,
            idleSampleFps: _options.IdleSampleFps,
            noFaceIdleThresholdSec: _options.NoFaceIdleThresholdSec);

        bool multipleFacesDetected = rawSamples.Count > 0 && ((double)multiFaceCount / rawSamples.Count) >= 0.05;
        bool subjectFaceUncertain = faceFoundCount > 0 && ((double)uncertainCount / faceFoundCount) >= 0.15;

        // M9.4: Optional active-speaker face↔speaker linking via inner-lip aperture motion.
        int faceTrackCount = 0;
        IReadOnlyList<FaceSpeakerLink>? faceSpeakerLinks = null;
        IReadOnlyList<FaceTrackInfo>? faceTracks = null;
        string? linkingNote = null;
        double effectiveBlinkFps = summary.EffectiveBlinkFps;

        if (multiTracker is not null && speakerTurns is { Count: > 0 })
        {
            double sampleStepSec = summary.EffectiveSampleFps > 0.1 ? 1.0 / summary.EffectiveSampleFps : 0.25;
            IReadOnlyList<FaceTrack> tracks = multiTracker.BuildTracks(sampleStepSec);
            FaceSpeakerLinkingResult linking = FaceSpeakerLinker.Link(tracks, speakerTurns);
            faceTrackCount = linking.FaceTrackCount;
            faceSpeakerLinks = linking.Links;
            faceTracks = BuildTrackInfos(linking);

            string? targetSpeaker = !string.IsNullOrWhiteSpace(subjectSpeaker)
                ? subjectSpeaker
                : settings.SubjectSpeaker;

            List<FaceSpeakerLink> subjectLinks = !string.IsNullOrWhiteSpace(targetSpeaker)
                ? linking.Links.Where(l => l.IsReliable && string.Equals(l.SpeakerId, targetSpeaker, StringComparison.Ordinal)).ToList()
                : [];

            if (subjectLinks.Count > 0)
            {
                FaceTrack linkedTrack = JoinTracks(subjectLinks.Select(l => linking.TracksById[l.TrackId]));
                HashSet<int> linkedShots = linkedTrack.Observations
                    .Select(o => ShotCutDetector.ShotIndex(shotCuts, o.TimeSec))
                    .ToHashSet();
                bool differsFromHeuristic = TrackDiffersFromSamples(linkedTrack, rawSamples);

                (rawSamples, double linkedShare) = ApplySubjectLink(
                    rawSamples,
                    BuildSamplesFromTrack(linkedTrack, frameMeta),
                    linkedShots,
                    shotCuts);
                bool coversSubject = linkedShare >= MinLinkedShareForCertainSubject;
                subjectFaceUncertain = !coversSubject && multipleFacesDetected;
                linkingNote = FormattableString.Invariant(
                    $"Subject face linked by lip motion (r = {subjectLinks[0].Correlation:0.00})");
                if (!coversSubject)
                {
                    linkingNote += FormattableString.Invariant(
                        $" in {linkedShare * 100.0:0}% of the frames; the most prominent face is used in other shots");
                }

                if (differsFromHeuristic && linkedTrack.DenseSamples is { Count: > 0 } dense)
                {
                    denseEarSeries = denseEarSeries
                        .Where(e => !linkedShots.Contains(ShotCutDetector.ShotIndex(shotCuts, e.TimeSec)))
                        .Concat(dense.Select(d => (d.TimeSec, d.Ear)))
                        .OrderBy(e => e.TimeSec)
                        .ToList();
                }
            }
            else if (multipleFacesDetected)
            {
                subjectFaceUncertain = true;
            }
        }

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
        IReadOnlyList<BlinkEvent> blinks = effectiveBlinkFps >= VisionCueDetector.MinBlinkSampleFps && adaptiveEarThreshold.HasValue
            ? BlinkDetector.DetectBlinks(denseEarSeries, effectiveBlinkFps, adaptiveEarThreshold.Value)
            : [];

        VisionCueDetectionResult detection = VisionCueDetector.Detect(
            rawSamples,
            blinks,
            faceCoverage,
            multipleFacesDetected,
            subjectFaceUncertain,
            acousticBaseline,
            settings,
            blinkSampleFps: effectiveBlinkFps,
            denseEarSamples: denseEarSeries,
            adaptiveEarThreshold: adaptiveEarThreshold);

        IReadOnlyList<string> finalNotes = linkingNote is not null
            ? [.. detection.QualityNotes, linkingNote]
            : detection.QualityNotes;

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
            QualityNotes: finalNotes,
            BlinkSampleFps: effectiveBlinkFps,
            FaceTrackCount: faceTrackCount,
            FaceSpeakerLinks: faceSpeakerLinks,
            FaceTracks: faceTracks,
            ShotCuts: shotCuts);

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
            EffectiveBlinkFps: effectiveBlinkFps,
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
            Rtf: Math.Round(rtf, 4),
            FaceTrackCount: faceTrackCount,
            FaceSpeakerLinks: faceSpeakerLinks);
    }

    /// <summary>
    /// Uses the linked face in the shots where the link was made and keeps the heuristic subject in all
    /// others, so a link in one short shot does not discard the rest of the video. Also returns the share
    /// of face frames that come from the link.
    /// </summary>
    public static (List<VisionSample> Samples, double LinkedShare) ApplySubjectLink(
        IReadOnlyList<VisionSample> heuristicSamples,
        IReadOnlyList<VisionSample> linkedSamples,
        IReadOnlySet<int> linkedShots,
        IReadOnlyList<double> shotCuts)
    {
        ArgumentNullException.ThrowIfNull(heuristicSamples);
        ArgumentNullException.ThrowIfNull(linkedSamples);
        ArgumentNullException.ThrowIfNull(linkedShots);

        var merged = new List<VisionSample>(heuristicSamples.Count);
        int faceFrames = 0;
        int linkedFrames = 0;
        for (int i = 0; i < heuristicSamples.Count; i++)
        {
            bool isLinked = linkedShots.Contains(ShotCutDetector.ShotIndex(shotCuts, heuristicSamples[i].TimeSec));
            VisionSample sample = isLinked ? linkedSamples[i] : heuristicSamples[i];
            merged.Add(sample);
            if (sample.FaceFound)
            {
                faceFrames++;
                linkedFrames += isLinked ? 1 : 0;
            }
        }

        return (merged, faceFrames > 0 ? (double)linkedFrames / faceFrames : 0.0);
    }

    /// <summary>Joins one person's tracks from different shots; they never overlap in time.</summary>
    private static FaceTrack JoinTracks(IEnumerable<FaceTrack> tracks)
    {
        List<FaceTrack> ordered = tracks.OrderBy(t => t.Observations[0].TimeSec).ToList();
        return new FaceTrack(
            ordered[0].TrackId,
            ordered.SelectMany(t => t.Observations).ToList(),
            ordered.Sum(t => t.VisibleSec),
            ordered.SelectMany(t => t.DenseSamples ?? []).ToList());
    }

    private static List<FaceTrackInfo> BuildTrackInfos(FaceSpeakerLinkingResult linking)
    {
        var infos = new List<FaceTrackInfo>(linking.TracksById.Count);
        foreach (FaceTrack track in linking.TracksById.Values)
        {
            IReadOnlyList<(double TimeSec, double Activity)> activity = linking.ActivityById[track.TrackId];
            double median = activity.Count > 0 ? RobustStats.Median(activity.Select(a => a.Activity).ToList()) : 0.0;
            var samples = new List<FaceTrackSample>(track.Observations.Count);
            int ai = 0;
            foreach (FaceTrackObservation obs in track.Observations)
            {
                while (ai < activity.Count && activity[ai].TimeSec < obs.TimeSec - 1e-6)
                {
                    ai++;
                }

                double? relative = median > 1e-9 && ai < activity.Count && activity[ai].TimeSec - obs.TimeSec < 0.15
                    ? Math.Round(activity[ai].Activity / median, 2)
                    : null;
                samples.Add(new FaceTrackSample(obs.TimeSec, obs.Box, relative));
            }

            FaceTrackScore? score = linking.Scores.FirstOrDefault(s => ReferenceEquals(s.Track, track));
            infos.Add(new FaceTrackInfo(
                track.TrackId,
                track.VisibleSec,
                samples,
                score?.SpeakerId,
                score is not null ? Math.Round(score.Correlation, 4) : null,
                score?.SecondCorrelation is double second ? Math.Round(second, 4) : null,
                score is not null ? Math.Round(score.ChunkWinRate, 3) : null,
                score?.ChunkCount ?? 0,
                score?.TransitionCount ?? 0,
                score?.AgreeingTransitions ?? 0));
        }

        return infos;
    }

    private static List<VisionSample> BuildSamplesFromTrack(
        FaceTrack track,
        List<(double TimeSec, int FaceCount)> frameMeta)
    {
        var obsByTime = new Dictionary<double, FaceTrackObservation>(track.Observations.Count);
        foreach (FaceTrackObservation obs in track.Observations)
        {
            obsByTime[obs.TimeSec] = obs;
        }

        var result = new List<VisionSample>(frameMeta.Count);
        foreach ((double timeSec, int faceCount) in frameMeta)
        {
            if (obsByTime.TryGetValue(timeSec, out FaceTrackObservation? obs))
            {
                result.Add(new VisionSample(
                    TimeSec: timeSec,
                    FaceFound: true,
                    Ear: obs.Ear,
                    YawDeg: obs.YawDeg,
                    PitchDeg: obs.PitchDeg,
                    RollDeg: obs.RollDeg,
                    GazeX: obs.GazeX,
                    GazeY: obs.GazeY,
                    FaceBox: obs.Box,
                    IsBlink: false,
                    GazeDirection: obs.GazeDirection,
                    HeadMotionDeg: obs.HeadMotionDeg,
                    FaceCount: faceCount));
            }
            else
            {
                result.Add(new VisionSample(
                    TimeSec: timeSec,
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
                    FaceCount: faceCount));
            }
        }

        return result;
    }

    private static bool TrackDiffersFromSamples(FaceTrack track, List<VisionSample> heuristicSamples)
    {
        var byTime = new Dictionary<double, FaceBox>();
        foreach (VisionSample s in heuristicSamples)
        {
            if (s.FaceFound && s.FaceBox is not null)
            {
                byTime[s.TimeSec] = s.FaceBox;
            }
        }

        int compared = 0;
        int matched = 0;
        foreach (FaceTrackObservation obs in track.Observations)
        {
            if (byTime.TryGetValue(obs.TimeSec, out FaceBox? hBox))
            {
                compared++;
                if (SubjectFaceTracker.ComputeIoU(obs.Box, hBox) >= 0.5)
                {
                    matched++;
                }
            }
        }

        return compared == 0 || ((double)matched / compared) < 0.80;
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
