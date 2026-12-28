# veritas-cue spec — Repository, projects, classes, UI layout (§3)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 3. Repository & solution structure

```
veritas-cue/
├─ .github/
│  └─ workflows/
│     ├─ ci.yml                    # build + unit tests on windows-latest
│     └─ release.yml               # on tag v*: publish + zip + GitHub Release
├─ docs/
│  ├─ SPEC.md                      # this file
│  ├─ DECISIONS.md                 # spike results / ADR log
│  ├─ CUE-DEFINITIONS.md           # what each cue means and does NOT mean
│  └─ images/
├─ native/
│  ├─ README.md
│  └─ whisper.cpp/build-whisper.ps1
├─ tools/
│  ├─ manifest.json
│  └─ .gitkeep
├─ models/
│  ├─ whisper/.gitkeep
│  ├─ diarization/.gitkeep
│  └─ vision/.gitkeep
├─ samples/
│  ├─ README.md                    # how to get test clips; no media committed
│  └─ .gitkeep
├─ exports/.gitkeep
├─ prompts/
│  ├─ linguistic-system.md         # LLM system prompt (section 5), copied to output
│  ├─ linguistic-window.schema.json
│  ├─ claims-extract.schema.json
│  └─ contradiction.schema.json
├─ src/
│  ├─ VeritasCue.Core/
│  ├─ VeritasCue.Media/
│  ├─ VeritasCue.Transcription/
│  ├─ VeritasCue.Diarization/
│  ├─ VeritasCue.Acoustics/
│  ├─ VeritasCue.Vision/
│  ├─ VeritasCue.Llm/
│  ├─ VeritasCue.Reporting/
│  ├─ VeritasCue.Cli/
│  └─ VeritasCue.App/
├─ tests/
│  ├─ VeritasCue.Core.Tests/
│  ├─ VeritasCue.Acoustics.Tests/
│  ├─ VeritasCue.Llm.Tests/
│  ├─ VeritasCue.Reporting.Tests/
│  └─ VeritasCue.IntegrationTests/  # [Trait("Category","Integration")], needs tools+models
├─ Directory.Build.props
├─ Directory.Packages.props
├─ global.json                     # sdk 10.0.x, rollForward latestFeature
├─ .editorconfig
├─ VeritasCue.sln
├─ setup.ps1
├─ README.md
├─ THIRD-PARTY-NOTICES.md
├─ LICENSE
└─ .gitignore
```

### 3.1 `Directory.Build.props`

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <PlatformTarget>x64</PlatformTarget>
    <InvariantGlobalization>false</InvariantGlobalization>
    <SatelliteResourceLanguages>en;bg</SatelliteResourceLanguages>
  </PropertyGroup>
</Project>
```
`VeritasCue.App` overrides `TargetFramework` to `net10.0-windows` and sets `<UseWPF>true</UseWPF>`. `VeritasCue.Vision` is `net10.0` (OpenCvSharp works there).

### 3.2 Project dependency graph (no cycles)

```
Core            ← (nothing)
Media           → Core
Transcription   → Core
Diarization     → Core
Acoustics       → Core
Vision          → Core
Llm             → Core
Reporting       → Core
Cli             → Core, Media, Transcription, Diarization, Acoustics, Vision, Llm, Reporting
App             → Core, Media, Transcription, Diarization, Acoustics, Vision, Llm, Reporting
```
`Core` defines all interfaces and DTOs; implementations live in leaf projects; composition root is `Cli/Program.cs` and `App/App.xaml.cs` via `IServiceCollection` extension methods (`AddVeritasMedia()`, `AddVeritasTranscription()`, …) — one per leaf project in a `ServiceCollectionExtensions.cs`.

### 3.3 Classes per project (single responsibility each)

**VeritasCue.Core**
| Type | Responsibility |
|------|----------------|
| `Models/*.cs` | All DTO records (section 4). |
| `Abstractions/IMediaAcquirer` | Resolve input (file/URL) → local media file. |
| `Abstractions/IMediaProbe` | Return `MediaProbe` for a file. |
| `Abstractions/IAudioExtractor` | Produce 16 kHz mono WAV(s). |
| `Abstractions/ITranscriber` | WAV → `Transcript`. |
| `Abstractions/IAcousticAnalyzer` | WAV + `Transcript` → `AcousticAnalysis`. |
| `Abstractions/IVisionAnalyzer` | Video → `VisionAnalysis`. |
| `Abstractions/ILinguisticAnalyzer` | `Transcript` → `LinguisticAnalysis`. |
| `Abstractions/ILlmClient` | One structured-JSON completion call. |
| `Abstractions/IReportExporter` | `AnalysisReport` → file. |
| `Abstractions/IToolLocator` | Resolve absolute paths of `ffmpeg.exe`, `ffprobe.exe`, `yt-dlp.exe`, `deno.exe`, models. |
| `Pipeline/AnalysisPipeline` | Runs stages in order, resume, progress, cancellation. |
| `Pipeline/PipelineStage` (enum) + `PipelineProgress` | Progress contract. |
| `Pipeline/JobStore` | Job dir, manifest, atomic artifact read/write. |
| `Baseline/BaselineService` | Pick baseline window; compute robust stats (median, MAD). |
| `Baseline/RobustStats` | Median, MAD, robust z = 0.6745·(x−median)/MAD. |
| `Fusion/CueFusionService` | Merge cue lists, de-duplicate overlapping cues, attach segment ids, build timeline lanes. |
| `Text/LanguageHeuristics` | Script ratio (Cyrillic vs Latin) per segment; syllable estimation bg/en. |
| `Text/TextNormalizer` | NFC normalize, collapse whitespace, lowercase invariant for matching quotes. |
| `Serialization/VeritasJson` | `JsonSerializerOptions` + source-gen `JsonSerializerContext` (section 4.4). |
| `Settings/*Options` | Options classes with DataAnnotations validation. |
| `Common/ProcessRunner` | Generic subprocess runner (UTF‑8, kill tree, stderr capture, progress line callback). |

**VeritasCue.Media**
| `FfprobeService : IMediaProbe` | `ffprobe -v error -print_format json -show_format -show_streams <file>` → `MediaProbe`. |
| `FfmpegService : IAudioExtractor` | Audio extraction (2.4 below), progress via `-progress pipe:1`. |
| `YtDlpService` | URL download, metadata JSON. |
| `MediaAcquirer : IMediaAcquirer` | Dispatch file vs URL; validate extension. |
| `ToolLocator : IToolLocator` | Search order: settings override → `<appdir>/tools` → repo-root `tools/` (dev) → `PATH`. |

**VeritasCue.Transcription**
| `WhisperTranscriber : ITranscriber` | Load model once (`WhisperFactory` singleton), process WAV, build segments/words. |
| `WhisperFactoryProvider` | Lazy singleton `WhisperFactory`, runtime order, disposal. |
| `LanguageDetector` | Global + per-chunk language detection for code-switching. |
| `WordAssembler` | Tokens → words; UTF‑8 integrity checks (6.4). |

**VeritasCue.Diarization**
| Type | Responsibility |
|------|----------------|
| `DiarizationOptions` | Model paths, `NumSpeakers` (null = auto), `Threshold` (default 0.5, calibrate in spike), `MinDurationOnSec` 0.3, `MinDurationOffSec` 0.5, `WindowShiftRatio` 0.1. |
| `SpeakerDiarizer : ISpeakerDiarizer` | Load 16 kHz float samples, run `OfflineSpeakerDiarization.ProcessWithCallback` (progress → `StageFraction`), map to `SpeakerTurn`s with ids `S1..Sn` ordered by first appearance. Model instance created per job and disposed (it is not thread-safe). |
| `SpeakerAssigner` | Assign each transcript word to the speaker turn with max overlap; split a Whisper segment at word boundaries when the speaker changes inside it (new ids `s0012a`, `s0012b`); mark words overlapped by ≥ 2 speakers for > 50 % of their duration as `Overlap`. |
| `SubjectSelector` | Default subject = speaker with the most speech seconds; ties → speaker with the longest single turn. Overridden by `SubjectSpeaker`. |
| `SpeakerStats` | Per speaker: total speech, turn count, mean turn length, F0 median (for UI labels like "S2 · 58 % · ~140 Hz"). |

**VeritasCue.Acoustics**
| `WavReader` | NAudio `WaveFileReader` → `float[]` (verify 16 kHz mono). |
| `FrameFeatureExtractor` | 25 ms window / 10 ms hop: RMS dBFS, ZCR. |
| `YinPitchTracker` | YIN F0 (75–500 Hz), threshold 0.15, parabolic interpolation, voicing prob. |
| `EnergyVad` | Adaptive energy VAD (noise floor = 10th percentile dB + 6 dB), hangover 200 ms. |
| `PauseDetector` | Silent gaps inside speech; uses VAD + word timestamps. |
| `SpeechRateAnalyzer` | Syllables/s per 5 s sliding window (hop 1 s) from words + `LanguageHeuristics`. |
| `AcousticCueDetector` | Compare per-window features to baseline → `Cue`s. |
| `SnrEstimator` | Speech-RMS p50 vs noise-RMS p10 → SNR dB, quality flag. |
| `AcousticAnalyzer : IAcousticAnalyzer` | Orchestrates the above. |

**VeritasCue.Vision**
| `FrameSampler` | `VideoCapture` read at `SampleFps` (default 10). |
| `FaceDetector` | OpenCV `FaceDetectorYN` with YuNet ONNX; largest face = subject. |
| `LandmarkDetector` | `FacemarkLBF` (`lbfmodel.yaml`), 68 points. |
| `BlinkDetector` | Eye Aspect Ratio (EAR); blink = EAR < 0.21 for 2–8 sampled frames (at 10 fps → 60–400 ms is NOT resolvable below 100 ms; documented limitation). |
| `HeadPoseEstimator` | `Cv2.SolvePnP` with 6 canonical 3D points → yaw/pitch/roll. |
| `GazeEstimator` | Approximate: head yaw/pitch + pupil offset within eye ROI (dark-blob centroid). Output labeled "approximate gaze shift". |
| `VisionCueDetector` | Blink rate per 10 s window, head-motion variance, gaze-shift events vs baseline. |
| `MultiFaceTracker` / `FaceSpeakerLinker` | Face tracks with stable ids; face↔speaker links from lip motion (reliable vs hint). |
| `ActiveSpeakerTimeline` | Which face belongs to the current speaker over time, or none; used by Face Cam. |
| `ShotCutDetector` | Hard shot cuts between decoded frames; face tracks and smoothing never cross a cut. |
| `VisionAnalyzer : IVisionAnalyzer` | Orchestration; frame-level skipped when no face. |

**VeritasCue.Llm**
| `LlmOptions` | Provider, endpoint, model, apiKeyRef, temperature, numCtx, timeout. |
| `OllamaClient : ILlmClient` | `/api/chat` (default) or `/api/generate`; `stream:false`, `format:<schema>`, `options:{temperature:0, num_ctx}`. |
| `OpenAiCompatibleClient : ILlmClient` | `/v1/chat/completions`, `response_format: {type:"json_schema", ...}`. |
| `AnthropicClient : ILlmClient` | `/v1/messages`, JSON enforced via tool-use schema. |
| `PromptLibrary` | Loads `prompts/*.md|*.json` from output dir (embedded resource fallback). |
| `TranscriptWindowBuilder` | Splits transcript into windows (6.7). |
| `LinguisticAnalyzer : ILinguisticAnalyzer` | Pass A (per-window cues), Pass B (claims), Pass C (contradictions). |
| `LlmResponseValidator` | JSON-schema shape check, quote verification against segment text, confidence floor, de-dup. |
| `LexiconPrefilter` | Deterministic bg/en hedging/evasion lexicon hits (no LLM) used as hints & offline fallback. |

**VeritasCue.Reporting**
| `JsonReportExporter` | `AnalysisReport` → indented UTF‑8 JSON (no BOM). |
| `MarkdownReportExporter` | Human-readable report (section 4.6 layout). |
| `ReportFileNamer` | `<sanitized-title>_<yyyyMMdd-HHmm>.{json,md}`; strips `\/:*?"<>|`, keeps Cyrillic. |

**VeritasCue.Cli** (`vcue.exe`)
| `Program` | `System.CommandLine`: `vcue analyze <input> [--lang auto|bg|en] [--no-vision] [--no-llm] [--model <path>] [--out <dir>] [--format json,md]`, `vcue doctor` (checks tools/models/Ollama). Console progress bar; Ctrl+C → cancel. Exit codes: 0 ok, 1 input error, 2 tool missing, 3 stage failed, 130 cancelled. |

**VeritasCue.App** (WPF)
| `App.xaml(.cs)` | Generic Host, DI, Serilog, theme, global exception handlers (`DispatcherUnhandledException`, `TaskScheduler.UnobservedTaskException`). |
| `Views/ShellWindow` | Layout (section 3.4). |
| `ViewModels/ShellViewModel` | Input, run/cancel commands, progress, current report. |
| `ViewModels/PlayerViewModel` | Owns `LibVLC` + `MediaPlayer`; `SeekTo(TimeSpan)`; exposes `Position` throttled to 10 Hz. |
| `ViewModels/TimelineViewModel` | Lanes, visible range, zoom, playhead. |
| `ViewModels/TranscriptViewModel` | Rows, current-row tracking, filter by cue type. |
| `ViewModels/CueDetailViewModel` | Selected cue: explanation, evidence, baseline values. |
| `ViewModels/SettingsViewModel` | Edit/validate settings; "Test Ollama" button. |
| `Controls/TimelineControl` | Custom `FrameworkElement` drawing lanes with `DrawingContext`; click → seek; hover tooltip; mouse-wheel zoom. |
| `Controls/DisclaimerBanner` | Non-dismissable for the session (collapsible, never hidden permanently). |
| `Services/SettingsStore` | `%APPDATA%\VeritasCue\settings.json`; API keys encrypted with DPAPI `CurrentUser`. |
| `Services/DialogService` | Open file, save file, message boxes. |
| `Converters/*` | `CueCategory → Brush`, `TimeSpan → "mm:ss.f"`. |

### 3.4 Main window layout

```
┌─────────────────────────────────────────────────────────────────────────┐
│ [Input: file path / YouTube URL ][Browse][Lang: Auto▾][☐Vision][Analyze]│
│ ⚠ Indicators reflect stress, hesitation or inconsistency — NOT proof of │
│   deception. (DisclaimerBanner)                                         │
├───────────────────────────────────────┬─────────────────────────────────┤
│                                       │ Cue details                     │
│        VideoView (LibVLC)             │  type, time, confidence,        │
│        ▶ ❚❚  00:01:23 / 00:12:40      │  explanation, quoted evidence,  │
│                                       │  baseline vs observed values    │
├───────────────────────────────────────┴─────────────────────────────────┤
│ Timeline (lanes): Vocal │ Pause │ Rate │ Face │ Linguistic │ Contradict.│
│ ──■────■■──────────■──────────|playhead|──────■───────────────────────  │
├─────────────────────────────────────────────────────────────────────────┤
│ Transcript (virtualized DataGrid)                                       │
│ Start | End | Lang | Text                              | Cue badges     │
├─────────────────────────────────────────────────────────────────────────┤
│ Status: stage 3/7 Transcribing… 42%  [Cancel]   | Export ▾ JSON / MD   │
└─────────────────────────────────────────────────────────────────────────┘
```
Cue color map (fixed, dark-theme friendly, also used in Markdown legend):

| Category | Hex | Lane |
|----------|-----|------|
| `VocalPitch`, `VocalEnergy` | `#FF8C42` | Vocal |
| `Pause`, `ResponseLatency` | `#4EA8DE` | Pause |
| `SpeechRate` | `#48BFE3` | Rate |
| `Blink`, `Gaze`, `HeadMovement` | `#B5179E` | Face |
| `Hedging`, `Evasive`, `Deflection`, `PronounShift`, `TenseShift`, `Filler` | `#F9C74F` | Linguistic |
| `Contradiction` | `#F94144` | Contradiction |

Severity maps to opacity: Low 0.45, Medium 0.7, High 1.0.

### 3.5 Video player specifics
- `Core.Initialize()` once at startup; one `LibVLC("--no-video-title-show","--quiet")`.
- **Airspace:** WPF elements cannot overlay `VideoView` except via its `Content`. Put the timeline and controls *outside* the `VideoView`.
- Seek: `MediaPlayer.Time = (long)ts.TotalMilliseconds`; if `!IsPlaying` call `Play()` then `SetPause(true)` after `Playing` event to render the frame.
- `MediaPlayer.TimeChanged` fires on a VLC thread → marshal with `Dispatcher.BeginInvoke`, throttle 100 ms.
- Transcript auto-scroll: binary search segment by start time; highlight row; do not steal scroll if user scrolled in last 3 s.
- Play the **original** source (not the wav). For URL inputs, play the downloaded file.

---
