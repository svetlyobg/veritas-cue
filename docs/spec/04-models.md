# veritas-cue spec — Data models & JSON schemas (§4)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 4. Data models & JSON schemas

### 4.1 Conventions
- All DTOs: `public sealed record` with `init` properties, immutable collections as `IReadOnlyList<T>`.
- Time: `double` **seconds** from media start (`startSec`, `endSec`), 3 decimals in JSON. No `TimeSpan` in DTOs (cleaner JSON); converters in UI.
- Ids: stable strings: segments `s0001`, words `s0001w003`, cues `c0001`, claims `k0001`.
- `schemaVersion` = `"1.0"` at the root of every artifact.

### 4.2 Records (C#; namespace `VeritasCue.Core.Models`)

```csharp
public enum LanguageCode { Unknown, Bg, En }
public enum SourceKind { LocalFile, YouTube }
public enum CueCategory { VocalPitch, VocalEnergy, Pause, SpeechRate, Blink, Gaze, HeadMovement,
                          Hedging, Evasive, Deflection, PronounShift, TenseShift, Contradiction,
                          ResponseLatency,   // drawn in the Pause lane
                          Filler }           // drawn in the Linguistic lane (M7.5)
public enum CueSource { Acoustic, Vision, Llm, Lexicon }
public enum Severity { Low, Medium, High }
public enum QualityFlag { Ok, LowSnr, Clipping, NoSpeech, ShortBaseline, NoFace, MultipleFaces,
                          MultipleSpeakersSuspected, LowAsrConfidence, LlmUnavailable,
                          DiarizationUnavailable, OverlappingSpeech, SubjectUncertain }

public sealed record MediaSource(SourceKind Kind, string OriginalInput, string LocalPath,
    string? Title, string? Uploader, string? VideoId, DateTimeOffset AcquiredUtc);

public sealed record MediaProbe(double DurationSec, bool HasAudio, bool HasVideo,
    string? VideoCodec, int? Width, int? Height, double? Fps,
    string? AudioCodec, int? AudioSampleRate, int? AudioChannels);

public sealed record TranscriptWord(string Id, string Text, double StartSec, double EndSec,
    float Probability);

public sealed record TranscriptSegment(string Id, double StartSec, double EndSec, string Text,
    LanguageCode Language, float AvgProbability, float NoSpeechProbability,
    IReadOnlyList<TranscriptWord> Words,
    string? Speaker = null,            // "S1".."Sn"; null before diarization
    bool Overlap = false);             // overlapping speech inside this segment

public sealed record SpeakerTurn(string Speaker, double StartSec, double EndSec);

public sealed record SpeakerInfo(string Id, string? Label,   // Label is user-editable, e.g. "Интервюиращ"
    double TotalSpeechSec, int TurnCount, double? F0MedianHz);

public sealed record DiarizationResult(string SchemaVersion, bool Enabled,
    int NumSpeakers, bool NumSpeakersWasGiven, string SubjectSpeaker,
    IReadOnlyList<SpeakerInfo> Speakers, IReadOnlyList<SpeakerTurn> Turns,
    double OverlapSec, IReadOnlyList<QualityFlag> Quality);

public sealed record Transcript(string SchemaVersion, LanguageCode DetectedLanguage,
    IReadOnlyDictionary<LanguageCode, double> LanguageShare,   // share of speech seconds
    bool CodeSwitchingDetected, string ModelName, IReadOnlyList<TranscriptSegment> Segments);

public sealed record BaselineStats(double WindowStartSec, double WindowEndSec, double SpeechSec,
    bool IsFallback,            // true => whole-recording robust stats were used
    double F0MedianHz, double F0MadHz, double RmsMedianDb, double RmsMadDb,
    double SyllablesPerSecMedian, double SyllablesPerSecMad,
    double PauseP95Sec, double? BlinksPerMinute, double? HeadMotionStdDeg);

public sealed record AcousticFrameSummary(double StartSec, double EndSec,
    double? F0MedianHz, double? F0StdHz, double RmsDb, double SyllablesPerSec, double VoicedRatio);

public sealed record AcousticAnalysis(string SchemaVersion, double SnrDb,
    IReadOnlyList<QualityFlag> Quality, BaselineStats Baseline,
    IReadOnlyList<AcousticFrameSummary> Windows,   // 1 s hop summaries for charts
    IReadOnlyList<Cue> Cues);

public sealed record VisionSample(double TimeSec, bool FaceFound, double? Ear,
    double? YawDeg, double? PitchDeg, double? RollDeg, double? GazeX, double? GazeY);

public sealed record VisionAnalysis(string SchemaVersion, double SampleFps,
    IReadOnlyList<QualityFlag> Quality, double FaceCoverage,   // 0..1
    IReadOnlyList<VisionSample> Samples, IReadOnlyList<Cue> Cues);

public sealed record Evidence(string? SegmentId, string? Quote,
    IReadOnlyDictionary<string, double>? Metrics);  // e.g. {"observed":245.1,"baselineMedian":180.2,"robustZ":3.4}

public sealed record Cue(string Id, CueCategory Category, CueSource Source, Severity Severity,
    double Confidence,          // 0..1
    double StartSec, double EndSec, string Title, string Explanation,
    IReadOnlyList<Evidence> Evidence, IReadOnlyList<string> RelatedCueIds,
    string? Speaker = null);           // always the subject in MVP; kept for future multi-subject

public sealed record Claim(string Id, string SegmentId, string Text, string? Subject,
    string? TimeReference, string? Place, IReadOnlyList<string> Quantities);

public sealed record LinguisticAnalysis(string SchemaVersion, string Provider, string Model,
    bool Completed, IReadOnlyList<QualityFlag> Quality,
    IReadOnlyList<Claim> Claims, IReadOnlyList<Cue> Cues);

public sealed record TimelineLane(string Name, string ColorHex, IReadOnlyList<string> CueIds);

public sealed record AnalysisReport(string SchemaVersion, string AppVersion, DateTimeOffset CreatedUtc,
    MediaSource Source, MediaProbe Probe, AnalysisSettings Settings, Transcript Transcript,
    DiarizationResult? Diarization,
    AcousticAnalysis Acoustics, VisionAnalysis? Vision, LinguisticAnalysis? Linguistics,
    IReadOnlyList<Cue> Cues,                 // fused, sorted by StartSec
    IReadOnlyList<TimelineLane> Lanes,
    IReadOnlyList<QualityFlag> Quality, string Disclaimer);

public sealed record AnalysisSettings(LanguageMode LanguageMode, string WhisperModel,
    bool Denoise, bool EnableVision, bool EnableLlm, double BaselineSec,
    IReadOnlyList<TimeRange>? SubjectRanges, LlmSettingsSnapshot? Llm, Thresholds Thresholds,
    bool EnableDiarization = true, int? NumSpeakers = null, double DiarizationThreshold = 0.5,
    string? SubjectSpeaker = null);    // null = auto (SubjectSelector)

public enum LanguageMode { Auto, AutoCodeSwitch, Bg, En }
public sealed record TimeRange(double StartSec, double EndSec);
public sealed record LlmSettingsSnapshot(string Provider, string Endpoint, string Model,
    double Temperature, int NumCtx);           // never contains API key

public sealed record Thresholds(
    double PitchRobustZ = 3.0, double EnergyRobustZ = 3.0, double RateRobustZ = 2.5,
    double MinPauseSec = 0.7, double PauseVsBaselineFactor = 1.5,
    double BlinkRateRobustZ = 2.5, double GazeShiftDeg = 15, double HeadMotionRobustZ = 3.0,
    double LlmMinConfidence = 0.6, int LlmMaxCuesPerWindow = 4);

public sealed record PipelineProgress(PipelineStage Stage, int StageIndex, int StageCount,
    double StageFraction, string Message);

public sealed record JobManifest(string SchemaVersion, string JobId, string Input,
    string SettingsHash, IReadOnlyList<StageRecord> Stages);
public sealed record StageRecord(PipelineStage Stage, StageStatus Status, DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc, string? Artifact, string? SettingsHash, string? Error);
```

### 4.3 Report JSON (example shape, abbreviated)

```json
{
  "schemaVersion": "1.0",
  "appVersion": "0.1.0",
  "createdUtc": "2026-12-20T17:30:00Z",
  "source": { "kind": "youTube", "originalInput": "https://youtu.be/…", "localPath": "…", "title": "Интервю", "videoId": "…" },
  "transcript": {
    "detectedLanguage": "bg", "languageShare": { "bg": 0.92, "en": 0.08 }, "codeSwitchingDetected": true,
    "segments": [ { "id": "s0001", "startSec": 0.0, "endSec": 4.32, "text": "Добър ден, благодаря за поканата.", "language": "bg",
                    "words": [ { "id": "s0001w001", "text": "Добър", "startSec": 0.0, "endSec": 0.41, "probability": 0.97 } ] } ]
  },
  "cues": [
    { "id": "c0007", "category": "pause", "source": "acoustic", "severity": "medium", "confidence": 0.8,
      "startSec": 83.20, "endSec": 85.10, "title": "Unusually long pause",
      "explanation": "1.9 s pause before answer; baseline 95th percentile is 0.8 s.",
      "evidence": [ { "segmentId": "s0041", "metrics": { "pauseSec": 1.9, "baselineP95": 0.8 } } ], "relatedCueIds": [] },
    { "id": "c0012", "category": "hedging", "source": "llm", "severity": "low", "confidence": 0.72,
      "startSec": 84.9, "endSec": 88.4, "title": "Hedging",
      "explanation": "Multiple qualifiers reduce commitment to the statement.",
      "evidence": [ { "segmentId": "s0042", "quote": "доколкото си спомням, може би беше вторник" } ], "relatedCueIds": ["c0007"] }
  ],
  "quality": ["ok"],
  "disclaimer": "These indicators reflect stress, hesitation, cognitive load or inconsistency. They are not proof of deception."
}
```

### 4.4 Serialization rules (MUST)
- `JsonSerializerOptions`: `PropertyNamingPolicy = JsonNamingPolicy.CamelCase`, `WriteIndented = true`, `Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }`, `DefaultIgnoreCondition = WhenWritingNull`, **`Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)`** — so Cyrillic is written literally, not as `\u0414`. (Do **not** use `UnsafeRelaxedJsonEscaping` for files that could be embedded in HTML later.)
- Use a source-generated `[JsonSerializable(typeof(AnalysisReport))] partial class VeritasJsonContext` for all root types.
- Files written with `new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)`.
- Ship `docs/schemas/analysis-report.schema.json` (JSON Schema draft 2020‑12) generated from the records by a unit test (`JsonSchemaExporter` in `System.Text.Json.Schema`), and a test that fails if the committed schema differs from the generated one.

### 4.5 LLM JSON schemas (in `prompts/`)

`linguistic-window.schema.json` (Pass A output):
```json
{
  "type": "object",
  "required": ["cues"],
  "properties": {
    "cues": {
      "type": "array", "maxItems": 4,
      "items": {
        "type": "object",
        "required": ["category", "segmentIds", "quote", "explanation", "confidence", "severity"],
        "properties": {
          "category": { "enum": ["hedging", "evasive", "deflection", "pronounShift", "tenseShift"] },
          "segmentIds": { "type": "array", "items": { "type": "string" }, "minItems": 1 },
          "quote": { "type": "string", "description": "Verbatim substring of the transcript, original language" },
          "explanation": { "type": "string", "description": "One or two sentences, in English" },
          "confidence": { "type": "number", "minimum": 0, "maximum": 1 },
          "severity": { "enum": ["low", "medium", "high"] }
        }
      }
    }
  }
}
```
`claims-extract.schema.json` (Pass B): `{ "claims": [ { "segmentId", "text", "subject", "timeReference", "place", "quantities": [string] } ] }`.
`contradiction.schema.json` (Pass C): `{ "contradictions": [ { "claimIdA", "claimIdB", "explanation", "confidence", "type": "direct|temporal|quantitative|factual-shift" } ] }`.

### 4.6 Markdown report layout
1. Title, source, duration, date, languages, model names.
2. **Disclaimer** block (blockquote, bold).
3. Data-quality section (SNR, flags, baseline window, fallback notice).
3a. Speakers table (id, label, speech %, turns, F0 median) and which one is the analyzed subject.
4. Summary table: count per category and severity.
5. Cue list ordered by time: `### [mm:ss.f–mm:ss.f] <Category> (<severity>, conf 0.xx)` + explanation + quoted evidence + metrics.
6. Contradiction pairs with both quotes and timestamps.
7. Full transcript with segment timestamps and speaker labels (`**S2 (subject):**`); segments with cues marked `⚑`.
8. Method notes (thresholds used) and limitations.

---
