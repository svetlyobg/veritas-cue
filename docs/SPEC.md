# veritas-cue — Technical Specification & Implementation Plan

> Audience: an AI coding agent (Antigravity) that will scaffold and build this repository.
> Rule for the agent: **follow this document literally**. Where it says MUST, do not substitute. Where it says "decide in spike", run the named spike and record the result in `docs/DECISIONS.md` before continuing.

**veritas-cue is a behavioral and linguistic cue analyzer, not a lie detector.** Every output the app shows MUST be phrased as "indicator / cue / inconsistency", never "lie / deception / guilty".

---

## 0. Baseline decisions (read first)

| # | Decision | Value | Why |
|---|----------|-------|-----|
| D1 | Target framework | `net10.0-windows` (WPF app) / `net10.0` (libraries) | .NET 8 LTS reached end of support on **2026‑11‑10**. .NET 10 is the current LTS (to Nov 2028). TFM is set once in `Directory.Build.props` so it can be changed in one place. |
| D2 | UI | **WPF** + MVVM (`CommunityToolkit.Mvvm`) + Fluent dark theme (`WPF-UI`) | Better data binding, virtualization and dark theme than WinForms. |
| D3 | Python | **None** at build or run time. `yt-dlp.exe` is a self-contained PyInstaller binary invoked as a subprocess; it is not a Python dependency. | Constraint. |
| D4 | Whisper integration | `Whisper.net` (P/Invoke wrapper, prebuilt `whisper.dll` per runtime package); default model `ggml-large-v3-turbo-q5_0.bin` | Avoids maintaining our own native build for MVP; q5_0 turbo = good bg accuracy at ~575 MB. |
| D5 | Native C++ code we own | **None in MVP.** DSP is managed C#. `native/` holds an *optional* CMake recipe to build `whisper.cpp` with custom flags. | Fewer marshaling bugs; DSP at 16 kHz mono is cheap in C#. |
| D6 | Video player | `LibVLCSharp.WPF` + `VideoLAN.LibVLC.Windows` | Plays mkv/webm/mov natively, frame-accurate-enough seeking by ms. |
| D7 | LLM | Provider abstraction: Ollama (default, local), OpenAI-compatible, Anthropic | Local-first. |
| D8 | Ollama endpoint | Default `POST http://localhost:11434/api/chat` with `format` = JSON schema; `/api/generate` supported as fallback | `/api/chat` separates system/user roles cleanly; JSON-schema `format` gives structured output. |
| D9 | Diarization | **In scope (M3.5).** Local speaker diarization via `sherpa-onnx` (`OfflineSpeakerDiarization`: pyannote segmentation 3.0 + speaker-embedding model + clustering). One speaker is the **subject**; baseline and cues are computed for the subject only. Manual `SubjectRanges` remain as an override/fallback. | whisper.cpp has no robust multilingual diarization; without speaker separation baselines mix voices and question/answer structure is lost. |
| D10 | Persistence | Per-job working folder with stage artifacts as JSON; no database | Debuggable, resumable. |

---

## 1. System architecture & data flow

### 1.1 Layer diagram

```mermaid
flowchart TB
  subgraph UI["VeritasCue.App (WPF, net10.0-windows)"]
    MW[MainWindow / Shell]
    VP[VideoPlayerView<br/>LibVLCSharp VideoView]
    TL[TimelineControl<br/>custom DrawingVisual]
    TR[TranscriptView<br/>virtualized DataGrid]
    ST[SettingsView]
  end

  subgraph ORCH["VeritasCue.Core (net10.0)"]
    PL[AnalysisPipeline<br/>IProgress + CancellationToken]
    FU[CueFusionService]
    BL[BaselineService]
    JS[JobStore<br/>stage artifacts / resume]
  end

  subgraph SVC["Managed services (net10.0)"]
    MED[VeritasCue.Media<br/>FfmpegService, FfprobeService, YtDlpService]
    TRN[VeritasCue.Transcription<br/>WhisperTranscriber]
    AC[VeritasCue.Acoustics<br/>Rms, YinPitch, Vad, Pauses, Rate]
    VIS[VeritasCue.Vision<br/>Face, Blink, Gaze, HeadPose]
    LLM[VeritasCue.Llm<br/>Ollama / OpenAI / Anthropic]
    REP[VeritasCue.Reporting<br/>Json + Markdown]
  end

  subgraph NATIVE["Native boundary (P/Invoke, loaded from runtimes/win-x64/native)"]
    WD[whisper.dll + ggml*.dll<br/>via Whisper.net.Runtime]
    CV[OpenCvSharpExtern.dll<br/>via OpenCvSharp4.runtime.win]
    VLC[libvlc.dll + plugins/<br/>via VideoLAN.LibVLC.Windows]
    SO[sherpa-onnx-c-api.dll + onnxruntime.dll<br/>via org.k2fsa.sherpa.onnx]
  end

  subgraph PROC["Subprocesses (tools/)"]
    FF[ffmpeg.exe / ffprobe.exe]
    YT[yt-dlp.exe]
    DN[deno.exe<br/>JS runtime required by yt-dlp for YouTube]
  end

  subgraph EXT["External endpoints"]
    OL[Ollama :11434]
    CL[Cloud LLM API]
  end

  MW --> PL
  PL --> MED --> FF
  MED --> YT --> DN
  YT --> FF
  PL --> TRN --> WD
  PL --> DIA[VeritasCue.Diarization<br/>SpeakerDiarizer, SpeakerAssigner] --> SO
  PL --> AC
  PL --> VIS --> CV
  PL --> LLM --> OL
  LLM --> CL
  PL --> BL --> FU
  FU --> REP
  PL --> JS
  VP --> VLC
```

### 1.2 Pipeline stages (sequential, each resumable)

| Stage | Id | Input | Output artifact (in job dir) | Service |
|-------|----|-------|------------------------------|---------|
| 0 | `acquire` | file path or URL | `source.<ext>`, `source.json` (`MediaSource`) | `YtDlpService` / copy-or-reference |
| 1 | `probe` | source | `probe.json` (`MediaProbe`) | `FfprobeService` |
| 2 | `extract-audio` | source | `audio.wav` (16 kHz, mono, s16le) + `audio-denoised.wav` (optional) | `FfmpegService` |
| 3 | `transcribe` | `audio[-denoised].wav` | `transcript.json` (`Transcript`, no speakers) | `WhisperTranscriber` |
| 3b | `diarize` | `audio.wav` + `transcript.json` | `speakers.json` (`DiarizationResult`) + `transcript.attributed.json` (`Transcript` with `Speaker` on every segment) | `SpeakerDiarizer`, `SpeakerAssigner` |
| 4 | `acoustics` | `audio.wav` + attributed transcript + subject | `acoustics.json` (`AcousticAnalysis`) | `AcousticAnalyzer` |
| 5 | `vision` (optional) | source video | `vision.json` (`VisionAnalysis`) | `VisionAnalyzer` |
| 6 | `linguistics` | attributed transcript + subject | `linguistics.json` (`LinguisticAnalysis`) | `LinguisticAnalyzer` |
| 7 | `fusion` | 3–6 | `report.json` (`AnalysisReport`) | `CueFusionService` |
| 8 | `export` (on demand) | report | `exports/<name>.json`, `exports/<name>.md` | `ReportExporter` |

Stages 4, 5, 6 are independent after stage 3 and MAY run concurrently (`Task.WhenAll`) — but vision and whisper both saturate CPU; default `MaxParallelStages = 1`, configurable.

### 1.3 Job directory & resume

- Root: `%LOCALAPPDATA%\VeritasCue\jobs\{jobId}\`
- `jobId` = first 16 hex chars of SHA‑256 over the **source identity only** (local: full path + size + mtime; URL: canonical video id). Settings are NOT part of the job id.
- Each stage has its own `settingsHash`, computed only from the settings that stage depends on (cumulative with upstream stages):
  - `acquire`, `probe`: none (source identity only)
  - `extract-audio`: `Denoise`, audio stream index
  - `transcribe`: + `LanguageMode`, `WhisperModel` (file name + size)
  - `diarize`: + `EnableDiarization`, `NumSpeakers`, `DiarizationThreshold`, segmentation/embedding model file names + sizes
  - `acoustics`: + (diarize hash) `SubjectSpeaker`, `BaselineSec`, `SubjectRanges`, acoustic `Thresholds`
  - `vision`: `EnableVision`, (diarize hash) `SubjectSpeaker`, `BaselineSec`, `SubjectRanges`, vision `Thresholds`
  - `linguistics`: attributed-transcript hash + `SubjectSpeaker` + `EnableLlm`, `Llm` snapshot, LLM `Thresholds`, prompt files hash
  - `fusion`: hashes of all its inputs
- `job.json` (`JobManifest`) lists each stage: `status` (`Pending|Running|Completed|Failed|Skipped`), `startedUtc`, `finishedUtc`, `artifact`, `settingsHash`, `error`.
- On start, a stage whose artifact exists and whose `settingsHash` matches is skipped. Changing only LLM settings re-runs 6–7 only. Changing only `SubjectSpeaker` re-runs 4–7 (never transcription or diarization).
- Artifacts written atomically: write `*.tmp` → `File.Move(tmp, final, overwrite: true)`.

### 1.4 Threading model

- All pipeline work runs off the UI thread (`Task.Run` at the boundary only; services are `async` all the way down).
- Progress: `IProgress<PipelineProgress>` created on UI thread (`Progress<T>` marshals to dispatcher). Throttle UI updates to ≤ 10/s.
- Cancellation: one `CancellationTokenSource` per job; linked token passed to every service. Subprocesses killed with `Process.Kill(entireProcessTree: true)` on cancel. Whisper.net honors the token between segments.

---

## 2. Tech stack, NuGet packages, native binaries

### 2.1 Central package management

`Directory.Packages.props` (root) with `ManagePackageVersionsCentrally=true`. Versions below were the latest stable on NuGet on 2026‑12‑20; the agent MUST pin exactly these and not float.

| Package | Version | Used by |
|---------|---------|---------|
| `Whisper.net` | 1.9.6 | Transcription |
| `Whisper.net.Runtime` | 1.9.6 | Transcription (CPU, default) |
| `Whisper.net.Runtime.Cuda` | 1.9.6 | Transcription (optional, build flag `-p:WhisperGpu=Cuda`) |
| `Whisper.net.Runtime.Vulkan` | 1.9.6 | Transcription (optional, `-p:WhisperGpu=Vulkan`) |
| `NAudio` | 3.4.0 | Acoustics (WAV reading only) |
| `MathNet.Numerics` | 5.0.0 | Acoustics (FFT, statistics) |
| `OpenCvSharp4` | 4.14.0.20261127 | Vision |
| `OpenCvSharp4.runtime.win` | 4.14.0.20261127 | Vision (native) |
| `LibVLCSharp` | 3.10.2 | App |
| `LibVLCSharp.WPF` | 3.10.2 | App |
| `VideoLAN.LibVLC.Windows` | 3.0.24 | App (native libvlc) |
| `CommunityToolkit.Mvvm` | 8.4.2 | App |
| `WPF-UI` | 4.3.0 | App (Fluent dark theme) |
| `Microsoft.Extensions.Hosting` | 10.0.16 | App, Cli |
| `Microsoft.Extensions.Http` | 10.0.16 | Llm |
| `Microsoft.Extensions.Options.DataAnnotations` | 10.0.16 | Core |
| `System.Security.Cryptography.ProtectedData` | 10.0.x (latest 10.0 patch) | App (DPAPI for API keys) |
| `Serilog.Extensions.Hosting` | 10.0.0 | App, Cli |
| `Serilog.Sinks.File` | 8.0.0 | App, Cli |
| `System.CommandLine` | 3.0.1 | Cli |
| `org.k2fsa.sherpa.onnx` | 2.0.4 | Diarization (managed API; native win-x64 runtime comes with it — verify in M3.5 spike that `sherpa-onnx-c-api.dll` and `onnxruntime.dll` land in `runtimes/win-x64/native`) |
| `xunit` | 2.9.3 | tests |
| `FluentAssertions` | 8.12.1 | tests (note: v8 has a commercial license for non-OSS use; this repo is MIT/OSS — acceptable; otherwise use `Shouldly`) |

Rules:
- Use `Microsoft.Extensions.*` **10.0.x**, not 11.x, to stay aligned with the net10 runtime.
- Whisper GPU runtime selection is done in `VeritasCue.Transcription.csproj` with conditional `PackageReference` on `$(WhisperGpu)`. Whisper.net picks the best available runtime at load time (`RuntimeOptions.RuntimeLibraryOrder`); set order `Cuda, Vulkan, Cpu`.

### 2.2 External binaries (fetched by `setup.ps1`, never committed)

| File | Source | Location |
|------|--------|----------|
| `ffmpeg.exe`, `ffprobe.exe` | BtbN FFmpeg-Builds, `ffmpeg-master-latest-win64-gpl.zip` (GitHub releases) | `tools/` |
| `yt-dlp.exe` | `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe` | `tools/` |
| `deno.exe` | `https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip` | `tools/` — **required**: since Nov 2025 yt-dlp needs an external JS runtime for YouTube; Deno is the default it looks for. |
| `ggml-large-v3-turbo-q5_0.bin` (**default**, ~575 MB), `ggml-large-v3-turbo.bin` (~1.6 GB), `ggml-medium.bin` (~1.5 GB, fallback) | `https://huggingface.co/ggerganov/whisper.cpp/resolve/main/<file>` | `models/whisper/` |
| `face_detection_yunet_2023mar.onnx` | opencv_zoo on GitHub (`models/face_detection_yunet/`) | `models/vision/` |
| `lbfmodel.yaml` | `kurnianggoro/GSOC2017` on GitHub (`data/lbfmodel.yaml`) | `models/vision/` |
| `sherpa-onnx-pyannote-segmentation-3-0.tar.bz2` → `model.onnx` | `https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-segmentation-models/sherpa-onnx-pyannote-segmentation-3-0.tar.bz2` (extract with `tar -xjf`, built into Windows 10+) | `models/diarization/pyannote-segmentation-3-0.onnx` |
| `wespeaker_en_voxceleb_resnet34.onnx` (default embedding) | `https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/wespeaker_en_voxceleb_resnet34.onnx` (note: `recongition` is the real tag spelling) | `models/diarization/` |
| `nemo_en_titanet_small.onnx` (alternative embedding) | same release, `nemo_en_titanet_small.onnx` | `models/diarization/` |

`setup.ps1` contract:
- Diarization models are group `diarization`; `-SkipDiarization` skips them.
- Params: `-WhisperModel <large-v3-turbo-q5_0|large-v3-turbo|medium>` (default `large-v3-turbo-q5_0`; `tiny/base/small` are deliberately not offered — too many Bulgarian ASR/punctuation errors that degrade the LLM stage), `-SkipVision`, `-SkipYtDlp`, `-Force`, `-ToolsDir`, `-ModelsDir`.
- Reads `tools/manifest.json`: `{ name, url, sha256 (nullable), extractFrom (nullable), target }`. If `sha256` is set, verify with `Get-FileHash` and fail hard on mismatch. "latest" URLs have `sha256: null` and print the computed hash.
- Uses `Invoke-WebRequest -UseBasicParsing`, `$ProgressPreference='SilentlyContinue'`, `Expand-Archive` to a temp dir then copies only the needed exe.
- Idempotent: skips files that exist unless `-Force`.
- Ends with a self-check: `ffmpeg -version`, `yt-dlp --version`, `deno --version`, file sizes of models; prints a table; exit code ≠ 0 on any failure.
- Requires PowerShell 7+ (`#Requires -Version 7.2`).

Licensing note for releases: ffmpeg GPL build and models are **not** redistributed in the release zip; users run `setup.ps1`. LibVLC (LGPL, dynamically loaded), OpenCV (Apache‑2.0), whisper.cpp (MIT) ship via NuGet runtime packages. Add `THIRD-PARTY-NOTICES.md`.

### 2.3 Native components & build

- **MVP: no custom native build.** All native code comes from NuGet runtime packages and lands in `bin/.../runtimes/win-x64/native/` (Whisper, OpenCV) and `bin/.../libvlc/win-x64/` (VLC).
- `native/whisper.cpp/` (optional, Milestone 9): `build-whisper.ps1` clones `ggml-org/whisper.cpp` at a pinned tag into `native/whisper.cpp/src` (gitignored), runs
  `cmake -B build -G "Visual Studio 17 2022" -A x64 -DBUILD_SHARED_LIBS=ON -DGGML_NATIVE=ON [-DGGML_CUDA=ON]` and `cmake --build build --config Release`, then copies `whisper.dll`, `ggml*.dll` to `native/bin/win-x64/`. The app loads them instead of the NuGet runtime when `Whisper:NativeLibraryPath` is set (Whisper.net `RuntimeOptions.LibraryPath`).
- Platform: **x64 only**. All projects: `<PlatformTarget>x64</PlatformTarget>`, `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` on executables.

---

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
| `Hedging`, `Evasive`, `Deflection`, `PronounShift`, `TenseShift` | `#F9C74F` | Linguistic |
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
                          ResponseLatency }   // drawn in the Pause lane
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

## 5. LLM system prompt (bg + en)

Stored in `prompts/linguistic-system.md`. The pipeline sends it as the `system` message for Pass A. Passes B/C use short task prompts (5.3, 5.4) with the same "Rules" section appended.

### 5.1 System prompt (verbatim)

```
You are a careful forensic-linguistics assistant. You analyze interview or speech
transcripts in Bulgarian (bg) and English (en), sometimes mixed in one sentence.
You do NOT decide whether anyone is lying. You only mark specific language cues that
an analyst may want to review. Precision matters far more than recall: when in doubt,
return no cue. An empty list is a correct and common answer.

INPUT FORMAT
You receive a window of transcript lines:
  [segmentId] [start-end seconds] [speaker] [lang] text
The header names the SUBJECT speaker (e.g. SUBJECT = S2). Other speakers are usually
interviewers or other participants. Report cues ONLY on the SUBJECT's lines. Use other
speakers' lines to understand which question is being answered: "evasive" and
"deflection" require a question from another speaker (or a restated question) right
before the subject's answer.
Lines marked CONTEXT are for understanding only; never report cues on them.
The transcript comes from automatic speech recognition and may contain recognition
errors, missing punctuation and wrong word boundaries. Never treat a likely
recognition error as a cue.

CUE CATEGORIES (report only these)
- hedging: stacked qualifiers that reduce commitment to a factual claim about the
  speaker's own actions or knowledge. One isolated softener is NOT enough.
  bg examples: "може би", "предполагам", "доколкото си спомням", "в общи линии",
  "така да се каже", "някак си", "не съм сигурен, но"
  en examples: "I guess", "sort of", "as far as I know", "I don't recall exactly",
  "to the best of my knowledge"
- evasive: the speaker is asked or addresses a direct question and answers with
  something that does not contain the requested information (non-answer, answering a
  different question, "that's not important", "въпросът не е в това",
  "не мога да коментирам", "това е друга тема"). Only when the question is visible
  in the window or the speaker restates it.
- deflection: abrupt switch to another topic, counter-question, or attack on the
  questioner right after a specific question ("А вие защо питате?", "What about them?").
- pronounShift: within the same narrative about the speaker's own actions, a change
  from first person singular to distancing forms (en: "I" -> "you"/"one"/"we"/passive;
  bg: 1st person verb forms -> "ние", generic "човек", impersonal "се" constructions,
  passive). See language notes.
- tenseShift: within one continuous account of a past event, an unexplained switch
  to present tense or, in Bulgarian, to the renarrative/inferential mood about the
  speaker's OWN experience. See language notes.

LANGUAGE NOTES — do NOT flag these, they are normal
Bulgarian:
- Bulgarian drops subject pronouns. A missing "аз" is never a cue.
- Double/multiple negation ("никой нищо не е казал") is grammatical, not evasive.
- Renarrative/inferential forms ("бил", "казал", "щял да") are normal when the
  speaker reports what OTHERS said or what they did not witness. Flag only when the
  speaker uses them about their own directly-experienced actions.
- Historical present in storytelling is common in spoken Bulgarian; flag tenseShift
  only if the switch happens exactly at a sensitive point AND is not the speaker's
  habit across the window.
- Politeness formulas ("Вижте", "Ами", "Значи", "Как да кажа") are fillers, not
  evasion, unless combined with an actual non-answer.
English:
- Historical present in anecdotes, "you" as generic pronoun in general statements,
  and fillers ("like", "you know", "well") are normal.
Both:
- Code-switching between bg and en, English loanwords, or technical jargon is never a cue.
- Emotion, rudeness, or a strong opinion is not a cue by itself.
- Repetition of the question before answering is not a cue by itself.

OUTPUT RULES
- Return ONLY JSON matching the provided schema. No prose outside JSON.
- "quote" MUST be copied verbatim from the transcript (same language, same spelling,
  Cyrillic stays Cyrillic). Keep it short: the minimal span that shows the cue.
- "segmentIds" MUST reference ids present in the non-CONTEXT lines.
- "explanation" in English, max 2 sentences, describe the linguistic feature
  neutrally. Never use the words "lie", "lying", "deceptive", "dishonest", "guilty".
- "confidence": your certainty that the linguistic feature is present (not that the
  person is deceptive). Use < 0.6 if unsure; such items will be discarded anyway.
- At most 4 cues per window. Prefer the strongest.
```

### 5.2 User message template (Pass A)
```
Language mode: {{languageMode}}   Primary language: {{primaryLanguage}}
SUBJECT = {{subjectSpeaker}}   Speakers: {{speakerList}}
Window {{index}}/{{count}}, {{startSec}}–{{endSec}} s.

CONTEXT (previous lines, do not report):
{{contextLines}}

ANALYZE:
{{windowLines}}
```

### 5.3 Pass B — claim extraction (task prompt)
```
Extract atomic factual claims the SUBJECT speaker makes (ignore other speakers' lines) about events, times, places, people,
quantities and their own actions. One claim = one checkable statement.
Skip opinions, feelings, rhetorical questions and claims about the future.
Keep "text" in the original language. Normalize times ("в 8 вечерта" -> timeReference "20:00")
when unambiguous; otherwise copy the phrase. Return JSON per schema.
```

### 5.4 Pass C — contradiction check (task prompt)
```
Below is a numbered list of claims made by ONE speaker in one recording, with
timestamps. Find pairs of claims that cannot both be true. Ignore:
- corrections the speaker explicitly makes ("не, всъщност...", "sorry, I mean...")
- different levels of precision ("вечерта" vs "около 8") — not a contradiction
- claims that may refer to different events, people or times
- likely speech-recognition errors (numbers that sound alike: "петнадесет"/"петдесет",
  "fifteen"/"fifty") — if this is the only difference, skip it
Return JSON per schema. An empty list is common and correct.
```

### 5.5 Post-validation in code (`LlmResponseValidator`) — MUST
1. Parse JSON; on failure retry once with message "Your previous reply was not valid JSON for the schema. Return only JSON." then give up for that window (`QualityFlag.LlmUnavailable` if > 30 % windows fail).
2. Drop items whose `segmentIds` are not in the analyzed (non-context) set.
3. Normalize (`TextNormalizer`: NFC, lowercase, collapse spaces, strip punctuation) and require `quote` to be a substring of the concatenated text of the referenced segments; else try fuzzy match (Levenshtein ratio ≥ 0.85 on a sliding window); else drop.
4. Drop `confidence < Thresholds.LlmMinConfidence`.
5. If the explanation contains banned words (`lie|lying|deceptive|dishonest|guilty|лъж|измам|виновен`), **drop the cue and log a warning** (it signals the model ignored the rules).
6. Map time: `StartSec/EndSec` = min/max of referenced segments, narrowed to word timestamps of the quote when found.
7. Contradictions: create one `Cue` (category `Contradiction`) at claim B's time, `RelatedCueIds`/evidence pointing to both segments with both quotes.

### 5.6 Recommended local models
Configurable; ship default `gemma3:12b` and document alternatives (`qwen3:14b`, `qwen2.5:14b`). **Bulgarian quality of 7–8B models is weak; run the Milestone 6 evaluation set before choosing the default.** `num_ctx` default 8192; temperature 0; `keep_alive` "10m".

---

## 6. Edge cases & error handling

### 6.1 Error model
- Services throw typed exceptions deriving from `VeritasCueException(string userMessage, string? technicalDetail)`: `ToolNotFoundException`, `ToolFailedException(exitCode, stderrTail)`, `MediaInvalidException`, `NoAudioStreamException`, `ModelNotFoundException`, `LlmUnavailableException`, `StageFailedException(stage, inner)`.
- Pipeline policy: stages 0–3 failing → job fails. Stages 4/5/6 failing → stage `Failed`, report still produced with `Quality` flag and a banner ("Linguistic analysis unavailable: Ollama not reachable at …").
- UI shows `userMessage`; "Details" expander shows technical detail + log file path (`%LOCALAPPDATA%\VeritasCue\logs\vcue-<date>.log`, Serilog rolling daily, 14 files).

### 6.2 Input & media
| Case | Handling |
|------|----------|
| Unsupported extension | Reject before probe. Allowed: `.mp4 .mov .mkv .webm` (case-insensitive). |
| File is not media / corrupt | `ffprobe` non-zero → `MediaInvalidException`. |
| **No audio stream** | `probe.HasAudio == false` → stop: "No audio track found". Vision-only analysis is not offered in MVP. |
| Silent audio (`NoSpeech`) | VAD speech < 5 s total → report with `NoSpeech`, skip 3–6. |
| Very long media (> 3 h) | Warn with estimated time; allow. |
| Audio stream selection | Pick default/first audio stream; settings allow `-map 0:a:<n>`. |
| Variable frame rate / rotation | Vision uses `VideoCapture.Get(PosMsec)` for time, not frame index. |
| Path with Cyrillic / spaces | Always `ProcessStartInfo.ArgumentList` (never a concatenated `Arguments` string). |
| ffmpeg extraction command | `ffmpeg -hide_banner -nostdin -y -i <in> -map 0:a:0 -vn -ac 1 -ar 16000 -c:a pcm_s16le -progress pipe:1 -nostats <out>.wav`; denoised variant adds `-af "highpass=f=80,lowpass=f=7800,afftdn=nf=-25"`. |

### 6.3 YouTube / yt-dlp
- Command: `yt-dlp --no-playlist --no-progress --newline --encoding utf-8 --ffmpeg-location <tools> --js-runtimes deno:<tools>\deno.exe -f "bv*[height<=720]+ba/b[height<=720]" --merge-output-format mkv -o "<jobdir>\source.%(ext)s" --print-json <url>`.
  - The `--js-runtimes` flag syntax MUST be verified against `yt-dlp --help` of the downloaded version in Milestone 2 (spike); record in DECISIONS.md.
- Env for the process: `PYTHONIOENCODING=utf-8`, `PYTHONUTF8=1`.
- Validate URL host in `{youtube.com, www.youtube.com, m.youtube.com, youtu.be, music.youtube.com}`; strip `list=` param.
- Errors to map: exit ≠ 0 + stderr contains `Sign in to confirm` / `Private video` / `Video unavailable` / `HTTP Error 429` → specific user messages. Suggest `yt-dlp -U` via a Settings button "Update yt-dlp" (runs `yt-dlp.exe -U`).
- Legal note in README: user is responsible for rights to analyze downloaded content.

### 6.4 UTF‑8 / Cyrillic across boundaries
- **Whisper.net**: model path and returned text are marshaled by the library. Our code never calls whisper.dll directly in MVP.
- If any custom P/Invoke is added later: use `[LibraryImport(..., StringMarshalling = StringMarshalling.Utf8)]`, never `CharSet.Ansi`/`Auto`; for returned `const char*` use `Marshal.PtrToStringUTF8`.
- **Token splitting risk**: Whisper BPE tokens can split a multi-byte Cyrillic character; per-token strings may then contain `U+FFFD`. `WordAssembler` MUST: (a) build words from tokens by concatenation, (b) if any resulting word contains `U+FFFD`, fall back to the segment text and distribute word timestamps proportionally by character count across whitespace-split words, and set word `Probability` = segment average. Unit test with a recorded Bulgarian fixture. **Spike in Milestone 3:** check whether Whisper.net 1.9.6 token text exhibits this for `bg`; record result.
- Subprocess output: `StandardOutputEncoding = StandardErrorEncoding = new UTF8Encoding(false)`.
- Console (Cli): `Console.OutputEncoding = Encoding.UTF8` at startup.
- Files: UTF‑8 without BOM everywhere; Markdown export too.
- Normalization: apply `string.Normalize(NormalizationForm.FormC)` to all transcript text before storage and comparison.
- Fonts: UI uses `Segoe UI Variable` / `Segoe UI` (full Cyrillic). Don't ship custom fonts without Cyrillic.

### 6.5 Language detection & code-switching
- `LanguageMode.Bg|En`: pass language to Whisper (`WithLanguage("bg"|"en")`).
- `Auto`: `WithLanguageDetection()`; restrict result to {bg, en}; if detected other with p < 0.5, choose higher of bg/en probability; if a non-bg/en language is clearly detected, warn and continue.
- `AutoCodeSwitch` (default): split audio into VAD chunks of 10–30 s (cut at pauses ≥ 300 ms), detect language per chunk, transcribe each chunk with its detected language, then offset timestamps. Segment `Language` = chunk language, overridden by `LanguageHeuristics` script ratio (> 70 % Cyrillic letters → bg; > 70 % Latin → en).
- Whisper tends to *translate* when forced to the wrong language — never force a single language in `AutoCodeSwitch` mode.
- Initial prompt (Whisper `WithPrompt`): for bg, a short Cyrillic sentence with punctuation, e.g. `"Добър ден. Това е интервю на български език."`, to bias towards Cyrillic output and punctuation.

### 6.6 Acoustic analysis edge cases
- **Baseline**: first `BaselineSec` (default 30) seconds **of detected speech** (not wall time), starting after the first 2 s of speech (skip greetings onset). If speech in the video < 15 s within the first 25 % of duration → `IsFallback = true`, use whole-recording robust stats and add `ShortBaseline`. User can override baseline window in the UI (drag on timeline) → re-runs stages 4, 5, 7.
- **Robust z-scores** (median/MAD), never mean/std. MAD floor: F0 5 Hz, RMS 1.5 dB, rate 0.3 syl/s to avoid z explosions.
- **Noise**: `SnrEstimator` < 10 dB → `LowSnr`, all acoustic cue confidences × 0.5, energy cues disabled. Transcription uses the denoised wav when `Denoise=true` or SNR < 10 dB; acoustic features always from the raw wav.
- **Clipping**: > 0.1 % samples at |x| ≥ 0.99 → `Clipping`; energy cues disabled.
- **Pitch octave errors**: discard F0 values outside [0.5×, 2×] the running median of last 0.5 s.
- **Pauses**: only gaps between words of the *same* speaker turn (no turn detection in MVP → any gap inside a segment or between consecutive segments with < 3 s gap); pause cue if `gap ≥ max(MinPauseSec, PauseVsBaselineFactor × baseline.PauseP95)`. Gaps > 5 s are "silence", not cues.
- **Speech rate**: syllables from words; bg syllable count = number of vowels `[аъоуеиюя]` (+ `ѝ`), en = vowel-group heuristic with silent-e rule. Windows with < 2 s voiced speech skipped.
- **Multiple speakers** (with diarization, default): all acoustic features, the baseline and cues use **only the subject's turns**. Baseline = first `BaselineSec` of the subject's speech. Pauses are measured only inside subject turns. Segments with `Overlap = true` are excluded from acoustic cues.
- **Response latency**: gap between the end of another speaker's turn and the start of the subject's next turn. `ResponseLatency` cue if gap ≥ max(1.0 s, `PauseVsBaselineFactor` × subject's baseline median response latency) and the other speaker's turn ended with a question (`?` in the transcript or a rising-F0 final 300 ms) — otherwise not a cue. Needs ≥ 3 measured latencies in the baseline window, else only the absolute 1.0 s rule with confidence × 0.5. Negative gaps (interruptions/overlap) are not cues.
- **Diarization disabled or failed** (`DiarizationUnavailable`): fall back to the F0 heuristic `MultipleSpeakersSuspected` (k-means k=2 on 10 s window F0 medians, clusters > 40 Hz apart, ≥ 20 % each) and manual `SubjectRanges`; without user action the report shows a prominent warning.
- `SubjectRanges` (manual), when set, intersect with the subject's turns.

### 6.7 LLM edge cases
- Windows: ~60 s or ≤ 1,200 tokens (estimate chars/3.5 for Cyrillic, chars/4 for Latin), aligned to segment boundaries, with 2 previous segments as CONTEXT.
- Claims pass: same windows. Contradiction pass: all claims in one call if ≤ 150 claims; else blocks of 150 with 50 overlapping, compared pairwise by block.
- Ollama not running: `GET /api/tags` health check before stage 6; failure → stage `Skipped` with `LlmUnavailable`; lexicon-only hedging cues are still emitted (`CueSource.Lexicon`, confidence 0.5, severity Low).
- Model not pulled: `/api/tags` lacks model → message "Run: ollama pull <model>".
- Timeouts: per call 120 s (configurable), Polly-free simple retry: 2 retries with 2 s/8 s backoff for transient HTTP (5xx, 408, connection refused) — implement with a small helper, no extra package.
- Cloud API keys: stored DPAPI-encrypted; never logged; `LlmSettingsSnapshot` excludes the key; report never contains endpoints with credentials.
- Privacy: when provider is not local, show a confirmation dialog the first time per job: "Transcript text will be sent to <host>."

### 6.8 Vision edge cases
- No face in > 50 % of samples → `NoFace`, no vision cues. Multiple faces → track the largest face whose center is nearest the previous subject box (IoU tracking); flag `MultipleFaces`.
- Low resolution (face box < 80 px tall) → disable blink cues (EAR unreliable).
- Glasses/occlusion: EAR distribution bimodality check; if not bimodal in baseline → disable blink cues for the job.
- Document clearly: gaze is approximate; blink detection at 10 fps misses very short blinks.

### 6.9 Cancellation & progress
- Every stage reports `StageFraction` 0..1:
  - ffmpeg: parse `out_time_us=` from `-progress pipe:1` ÷ duration.
  - yt-dlp: parse `[download]  42.3%` lines.
  - Whisper: Whisper.net progress handler (`WithProgressHandler`) or processed-seconds ÷ total.
  - Acoustics/vision: processed samples ÷ total.
  - LLM: windows done ÷ total.
- Cancel → kill process tree, dispose `WhisperProcessor`, mark stage `Pending` (not `Failed`), delete `*.tmp`. Cli exits 130.
- App shutdown during a job → cancel and wait ≤ 5 s.

---

## 7. Step-by-step build plan for Antigravity

Each milestone ends with: `dotnet build -c Release` with zero warnings, `dotnet test --filter Category!=Integration` green, a commit `feat(mX): <summary>`, and an update to `docs/DECISIONS.md` if a spike was run. Do not start a milestone before the previous one passes.

### M0 — Repository scaffold
1. Create folder tree from section 3 (with `.gitkeep` files).
2. `global.json` → SDK `10.0.100`, `rollForward: latestFeature`.
3. `Directory.Build.props`, `Directory.Packages.props` (versions table 2.1), `.editorconfig` (file-scoped namespaces, `var` when apparent, 4 spaces, CRLF for `.ps1`/`.sln` only).
4. `dotnet new sln -n VeritasCue`; create projects: `classlib` ×7, `console` (Cli), `wpf` (App), `xunit` ×5; add to solution and references per 3.2.
5. Update `.gitignore`: keep existing rules; add `native/whisper.cpp/src/`, `native/bin/`, `models/**/*.onnx`, `models/**/*.yaml` except `!models/**/.gitkeep`, `tools/*.exe`, `tools/*.zip`, `*.tmp`, `TestResults/`, `publish/`, `artifacts/`. Remove nothing.
6. Rewrite `README.md` (keep disclaimer; remove the "Option A: CMake / pure C++" text, replace with .NET build steps), add `THIRD-PARTY-NOTICES.md`, `docs/CUE-DEFINITIONS.md` skeleton.
7. `ci.yml`: `windows-latest`, `actions/setup-dotnet` with `global-json-file`, `dotnet restore`, `dotnet build -c Release --no-restore`, `dotnet test -c Release --no-build --filter Category!=Integration`.
**Done when:** CI green on empty projects.

### M1 — Core models, serialization, tool runner, setup.ps1
1. All records/enums from 4.2; `VeritasJsonContext`; schema export test (4.4).
2. `ProcessRunner` (UTF‑8, ArgumentList, kill tree, line callback, stderr tail 8 KB, timeout).
3. `ToolLocator`, `JobStore` (atomic writes, manifest).
4. `setup.ps1` + `tools/manifest.json` (2.2).
5. Tests: JSON round-trip with Cyrillic (assert literal `"Добър"` appears in output bytes), atomic write, job id stability.
**Done when:** `./setup.ps1` (default model) downloads everything and self-check passes on a clean Windows machine.

### M2 — Media stage (Cli)
1. `FfprobeService`, `FfmpegService`, `YtDlpService`, `MediaAcquirer`.
2. Spike: confirm yt-dlp JS-runtime flag and that a public YouTube URL downloads with `deno.exe` from `tools/`.
3. `vcue analyze <input> --no-llm --no-vision` runs stages 0–2 and prints probe + wav path; `vcue doctor`.
4. Integration tests (`Category=Integration`): local mp4 with Cyrillic filename; file without audio → `NoAudioStreamException`.

### M3 — Transcription (MVP console pipeline)
1. `WhisperFactoryProvider`, `WhisperTranscriber` with token timestamps, `LanguageDetector`, `WordAssembler`.
2. Spike: `U+FFFD` in Bulgarian token text (6.4); per-chunk language detection speed.
3. `vcue analyze` writes `transcript.json` and a plain `.srt` for manual verification.
**Done when:** a 2-min bg sample and a 2-min en sample produce correct Cyrillic/Latin text with word timestamps (spot-check 10 words ±0.3 s).
**This is the MVP console pipeline milestone.**

### M3.5 — Speaker diarization (inserted after M4 was built; do BEFORE M5)
1. Spike: add `org.k2fsa.sherpa.onnx` 2.0.4, extend `setup.ps1`/`manifest.json` (group `diarization`, pinned sha256). On the user's real clips (≥ 1 two-person interview, 1 single speaker, 1 with 3+ speakers if available) compare `wespeaker_en_voxceleb_resnet34` vs `nemo_en_titanet_small`, and `Threshold` ∈ {0.4, 0.5, 0.6, 0.7} with `NumSpeakers = null`. Record: detected speaker count vs truth, rough turn-boundary error, RTF. Choose defaults; record in DECISIONS.md.
2. Models & enums from 4.2 (`SpeakerTurn`, `SpeakerInfo`, `DiarizationResult`, new fields, `ResponseLatency`, new `QualityFlag`s, `PipelineStage.Diarize` inserted after `Transcribe`); regenerate `analysis-report.schema.json`.
3. `VeritasCue.Diarization` project (3.3), stage `diarize` (1.2) with per-stage hash (1.3).
4. Rework M4 code: `BaselineService`, `PauseDetector`, `SpeechRateAnalyzer`, `AcousticCueDetector` take the attributed transcript + subject; add `ResponseLatency`; keep the F0 heuristic only as fallback.
5. CLI: `--speakers <n>`, `--subject S2`, `--no-diarization`; print a speaker table (id, speech %, turns, F0 median) and which one is the subject.
6. Tests: `SpeakerAssigner` (segment split at speaker change, overlap marking), `SubjectSelector`, response-latency rule (question vs statement), hash invalidation (`SubjectSpeaker` change must not invalidate `transcribe`/`diarize`).
**Done when:** on a two-person interview the subject is auto-selected correctly, the transcript shows speaker labels, and acoustic cues fall only inside subject turns.

### M4 — Acoustic analysis
1. `WavReader`, `FrameFeatureExtractor`, `YinPitchTracker`, `EnergyVad`, `SnrEstimator`, `PauseDetector`, `SpeechRateAnalyzer`, `BaselineService`, `AcousticCueDetector`, `AcousticAnalyzer`.
2. Unit tests with synthetic signals: 200 Hz sine → F0 200±2 Hz; 100→250 Hz chirp; injected 1.5 s silence → one pause cue; white noise at −30 dBFS → SNR flag.
3. Cli prints cue table.

### M5 — Fusion & reporting
1. `CueFusionService` (merge cues overlapping > 50 % of same category; link cross-category cues within ±1 s via `RelatedCueIds`; severity from |z|: 2.5–3.5 Low, 3.5–5 Medium, > 5 High for acoustic/vision; from LLM field otherwise).
2. `JsonReportExporter`, `MarkdownReportExporter`, `ReportFileNamer`.
3. Golden-file tests for Markdown output (bg + en fixtures).
**Done when:** `vcue analyze sample.mp4 --no-llm --format json,md` produces both reports.

### M6 — Linguistic analysis (LLM)
1. `ILlmClient` ×3, `PromptLibrary`, `TranscriptWindowBuilder`, `LexiconPrefilter`, `LlmResponseValidator`, `LinguisticAnalyzer`.
2. Tests with a fake `HttpMessageHandler`: valid JSON, invalid JSON retry, hallucinated quote dropped, banned word dropped, unknown segment id dropped.
3. Evaluation set: `samples/eval/` (gitignored media; committed transcripts `*.transcript.json` + expected cues `*.expected.json`), 10 bg + 10 en windows including **negative** examples (pro-drop, double negation, renarrative about others). `vcue eval` command prints precision/recall per category. Choose default Ollama model by best precision with recall ≥ 0.4; record in DECISIONS.md.

### M7 — WPF UI
1. Host/DI in `App.xaml.cs`; WPF-UI dark theme; `ShellWindow` layout (3.4); `DisclaimerBanner`.
2. `PlayerViewModel` + `VideoView` (3.5); `TranscriptViewModel` with click-to-seek and current-row highlight.
3. `TimelineControl` (lanes, colors, zoom, playhead, click-to-seek, tooltip).
4. Progress/cancel bar bound to `PipelineProgress`; error banner with details.
5. Speakers panel: list speakers (id, editable label, speech %, color), subject picker (changing it re-runs 4–7 only), speaker color stripe in the transcript and a thin speaker lane on the timeline; cues of non-subject speakers are never shown.
6. Settings page (diarization on/off, number of speakers or auto, threshold; whisper model picker from `models/whisper/*.bin`, default `ggml-large-v3-turbo-q5_0.bin`, language mode, vision toggle, LLM provider/endpoint/model, "Test connection", thresholds, baseline seconds).
7. Export menu (JSON/MD via `SaveFileDialog`, default folder `exports/`).
8. Open previous job (`File → Open report…` loads `report.json`).
**Done when:** full flow works on bg and en samples; seeking from transcript and timeline lands within 0.5 s.

### M8 — Vision module (optional toggle)
1. Vision classes (3.3), models from `models/vision/`.
2. Tests on a short recorded clip (integration).
3. Face lane appears in the timeline only when enabled and `FaceCoverage ≥ 0.5`.

### M9 — Hardening & optional extras
1. Manual `SubjectRanges` UI (drag on timeline) as override/fallback for diarization.
2. Optional GPU runtimes (`-p:WhisperGpu=Cuda|Vulkan`), `native/whisper.cpp/build-whisper.ps1`.
3. Diarization quality: optional face↔speaker linking (active-speaker via mouth-landmark motion) so vision cues follow the subject when several faces are on screen.
4. Performance pass: whisper threads = physical cores; vision sampling adaptive.

### M10 — Packaging & GitHub Release
1. `dotnet publish src/VeritasCue.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -o publish/app` (single-file is NOT used: native DLLs and VLC plugins must stay as files).
2. Same for Cli into `publish/app` (shared folder).
3. Copy `setup.ps1`, `tools/manifest.json`, `prompts/`, empty `models/`, `tools/`, `README.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md` into the package.
4. Zip → `veritas-cue-<version>-win-x64.zip`; `release.yml` on tag `v*` attaches the zip and SHA‑256 to the GitHub Release.
5. First-run check in the app: missing tools/models → dialog with "Run setup.ps1" button (starts `pwsh -ExecutionPolicy Bypass -File setup.ps1` in a visible console).
6. Version from tag via `-p:Version=${{ github.ref_name }}` (strip `v`).

---

## 8. Non-goals (explicitly out of scope)
- Any "truth score", "deception probability" or single aggregated verdict number.
- Real-time / live camera analysis.
- Cloud processing of audio/video (only transcript text may go to a cloud LLM, opt-in).
- Languages other than bg/en.
- Python, Electron, or a web backend.

## 9. Resolved decisions & open items
Resolved by the maintainer (2026-12-20):
1. Default Whisper model: **`ggml-large-v3-turbo-q5_0.bin`**. Alternatives in Settings/`setup.ps1`: full `ggml-large-v3-turbo.bin`, `ggml-medium.bin`.
2. Target framework: **.NET 10 (LTS)**. No net8.0 target.
3. Managed C# DSP (no own native DLL) and Ollama `/api/chat` confirmed.

Still open:
1. Default local LLM — decided by the M6 evaluation.
