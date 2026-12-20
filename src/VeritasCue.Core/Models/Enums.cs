namespace VeritasCue.Core.Models;

public enum LanguageCode
{
    Unknown,
    Bg,
    En,
}

public enum SourceKind
{
    LocalFile,
    YouTube,
}

public enum CueCategory
{
    VocalPitch,
    VocalEnergy,
    Pause,
    SpeechRate,
    Blink,
    Gaze,
    HeadMovement,
    Hedging,
    Evasive,
    Deflection,
    PronounShift,
    TenseShift,
    Contradiction,
}

public enum CueSource
{
    Acoustic,
    Vision,
    Llm,
    Lexicon,
}

public enum Severity
{
    Low,
    Medium,
    High,
}

public enum QualityFlag
{
    Ok,
    LowSnr,
    Clipping,
    NoSpeech,
    ShortBaseline,
    NoFace,
    MultipleFaces,
    MultipleSpeakersSuspected,
    LowAsrConfidence,
    LlmUnavailable,
}

public enum LanguageMode
{
    Auto,
    AutoCodeSwitch,
    Bg,
    En,
}

public enum PipelineStage
{
    Acquire,
    Probe,
    ExtractAudio,
    Transcribe,
    Acoustics,
    Vision,
    Linguistics,
    Fusion,
    Export,
}

public enum StageStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Skipped,
}
