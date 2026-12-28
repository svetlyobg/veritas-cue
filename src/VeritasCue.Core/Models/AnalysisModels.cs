namespace VeritasCue.Core.Models;

public sealed record BaselineStats(
    double WindowStartSec,
    double WindowEndSec,
    double SpeechSec,
    bool IsFallback,
    double F0MedianHz,
    double F0MadHz,
    double RmsMedianDb,
    double RmsMadDb,
    double SyllablesPerSecMedian,
    double SyllablesPerSecMad,
    double PauseP95Sec,
    double? BlinksPerMinute,
    double? HeadMotionStdDeg);

public sealed record AcousticFrameSummary(
    double StartSec,
    double EndSec,
    double? F0MedianHz,
    double? F0StdHz,
    double RmsDb,
    double SyllablesPerSec,
    double VoicedRatio);

public sealed record ResponseLatencyMeasurement(
    double PromptEndSec,
    double AnswerStartSec,
    double LatencySec,
    double ThresholdSec,
    bool ExceedsThreshold,
    string PromptSpeaker,
    string AnswerSpeaker,
    bool IsQuestion);

public sealed record FillerMarker(
    double StartSec,
    double EndSec,
    string Text,
    bool IsAcousticFallback,
    double Confidence,
    string? SegmentId = null,
    string? Speaker = null);

public sealed record AcousticAnalysis(
    string SchemaVersion,
    double SnrDb,
    IReadOnlyList<QualityFlag> Quality,
    BaselineStats Baseline,
    IReadOnlyList<AcousticFrameSummary> Windows,
    IReadOnlyList<Cue> Cues,
    IReadOnlyList<ResponseLatencyMeasurement>? ResponseLatencies = null,
    IReadOnlyList<FillerMarker>? Fillers = null);

public sealed record FaceBox(
    double X,
    double Y,
    double Width,
    double Height);

public sealed record VisionSample(
    double TimeSec,
    bool FaceFound,
    double? Ear,
    double? YawDeg,
    double? PitchDeg,
    double? RollDeg,
    double? GazeX,
    double? GazeY,
    FaceBox? FaceBox = null,
    bool IsBlink = false,
    string? GazeDirection = null,
    double? HeadMotionDeg = null,
    int FaceCount = 0);

public sealed record FaceSpeakerLink(
    string TrackId,
    string SpeakerId,
    double Correlation,
    int SampleCount,
    double VisibleSec,
    double? SecondCorrelation = null,
    double? ChunkWinRate = null,
    int ChunkCount = 0,
    bool IsReliable = false,
    int TransitionCount = 0,
    int AgreeingTransitions = 0);

public sealed record FaceTrackSample(
    double TimeSec,
    FaceBox Box,
    double? LipActivity = null);

/// <summary>One tracked face. <c>LipActivity</c> is relative to the track's own median (1.0 = typical).</summary>
public sealed record FaceTrackInfo(
    string TrackId,
    double VisibleSec,
    IReadOnlyList<FaceTrackSample> Samples,
    string? BestSpeakerId = null,
    double? BestCorrelation = null,
    double? SecondCorrelation = null,
    double? ChunkWinRate = null,
    int ChunkCount = 0,
    int TransitionCount = 0,
    int AgreeingTransitions = 0);

public sealed record VisionAnalysis(
    string SchemaVersion,
    double SampleFps,
    IReadOnlyList<QualityFlag> Quality,
    double FaceCoverage,
    IReadOnlyList<VisionSample> Samples,
    IReadOnlyList<Cue> Cues,
    double? BaselineBlinksPerMinute = null,
    double? BaselineHeadMotionDegPerSec = null,
    IReadOnlyList<string>? QualityNotes = null,
    double? BlinkSampleFps = null,
    int FaceTrackCount = 0,
    IReadOnlyList<FaceSpeakerLink>? FaceSpeakerLinks = null,
    IReadOnlyList<FaceTrackInfo>? FaceTracks = null,
    IReadOnlyList<double>? ShotCuts = null);

public sealed record Evidence(
    string? SegmentId,
    string? Quote,
    IReadOnlyDictionary<string, double>? Metrics);

public sealed record Cue(
    string Id,
    CueCategory Category,
    CueSource Source,
    Severity Severity,
    double Confidence,
    double StartSec,
    double EndSec,
    string Title,
    string Explanation,
    IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<string> RelatedCueIds,
    string? Speaker = null);

public sealed record Claim(
    string Id,
    string SegmentId,
    string Text,
    string? Subject,
    string? TimeReference,
    string? Place,
    IReadOnlyList<string> Quantities);

public sealed record LinguisticAnalysis(
    string SchemaVersion,
    string Provider,
    string Model,
    bool Completed,
    IReadOnlyList<QualityFlag> Quality,
    IReadOnlyList<Claim> Claims,
    IReadOnlyList<Cue> Cues);

public sealed record TimelineLane(
    string Name,
    string ColorHex,
    IReadOnlyList<string> CueIds);

public sealed record AnalysisReport(
    string SchemaVersion,
    string AppVersion,
    DateTimeOffset CreatedUtc,
    MediaSource Source,
    MediaProbe Probe,
    AnalysisSettings Settings,
    Transcript Transcript,
    DiarizationResult? Diarization,
    AcousticAnalysis Acoustics,
    VisionAnalysis? Vision,
    LinguisticAnalysis? Linguistics,
    IReadOnlyList<Cue> Cues,
    IReadOnlyList<TimelineLane> Lanes,
    IReadOnlyList<QualityFlag> Quality,
    string Disclaimer,
    IReadOnlyList<string>? Limitations = null);
