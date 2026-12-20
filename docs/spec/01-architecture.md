# veritas-cue spec — Architecture & data flow (§1)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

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
