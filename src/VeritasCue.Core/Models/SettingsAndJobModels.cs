namespace VeritasCue.Core.Models;

public sealed record TimeRange(double StartSec, double EndSec);

public sealed record LlmSettingsSnapshot(
    string Provider,
    string Endpoint,
    string Model,
    double Temperature,
    int NumCtx);

public sealed record Thresholds(
    double PitchRobustZ = 3.0,
    double EnergyRobustZ = 3.0,
    double RateRobustZ = 2.5,
    double MinPauseSec = 0.7,
    double PauseVsBaselineFactor = 1.5,
    double BlinkRateRobustZ = 2.5,
    double GazeShiftDeg = 15.0,
    double HeadMotionRobustZ = 3.0,
    double LlmMinConfidence = 0.6,
    int LlmMaxCuesPerWindow = 4);

public sealed record AnalysisSettings(
    LanguageMode LanguageMode,
    string WhisperModel,
    bool Denoise,
    bool EnableVision,
    bool EnableLlm,
    double BaselineSec,
    IReadOnlyList<TimeRange>? SubjectRanges,
    LlmSettingsSnapshot? Llm,
    Thresholds Thresholds,
    bool EnableDiarization = true,
    int? NumSpeakers = null,
    double DiarizationThreshold = 0.7,
    string? SubjectSpeaker = null,
    string? ImportedSrtPath = null);

public sealed record PipelineProgress(
    PipelineStage Stage,
    int StageIndex,
    int StageCount,
    double StageFraction,
    string Message);

public sealed record StageRecord(
    PipelineStage Stage,
    StageStatus Status,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc,
    string? Artifact,
    string? SettingsHash,
    string? Error);

public sealed record JobManifest(
    string SchemaVersion,
    string JobId,
    string Input,
    string SettingsHash,
    IReadOnlyList<StageRecord> Stages);
