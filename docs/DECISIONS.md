# Architecture Decisions & Spike Log

This file records technical decisions and spike verification results referenced by [`docs/SPEC.md`](SPEC.md).

## Baseline Decisions (2026-12-20)

- **D1 — Target framework:** `net10.0-windows` (WPF app) and `net10.0` (libraries/CLI), pinned via `Directory.Build.props`.
- **D2 — UI:** WPF + `CommunityToolkit.Mvvm` + `WPF-UI` Fluent dark theme.
- **D3 — No Python:** Zero Python runtime or build dependencies. External tools (`ffmpeg`, `ffprobe`, `yt-dlp`, `deno`) are standalone Windows executables managed by `setup.ps1`.
- **D4 — Transcription:** `Whisper.net` with default model `ggml-large-v3-turbo-q5_0.bin`.
- **D5 — DSP:** Pure managed C# in `VeritasCue.Acoustics` (no custom native C++ DLL in MVP).
- **D6 — Video player:** `LibVLCSharp.WPF` + `VideoLAN.LibVLC.Windows`.
- **D7 / D8 — LLM:** Local Ollama default via `POST http://localhost:11434/api/chat` with JSON-schema `format`; OpenAI-compatible and Anthropic providers supported.
- **D9 — Diarization:** In scope (M3.5). Local speaker diarization via `org.k2fsa.sherpa.onnx` 2.0.4 (`OfflineSpeakerDiarization`: `pyannote-segmentation-3-0.onnx` + `wespeaker_en_voxceleb_resnet34.onnx` + fast clustering, default threshold `0.7`). Baseline and cues are computed for the subject speaker only; manual `SubjectRanges` remain as override/fallback.
- **D10 — Persistence:** Per-job folder under `%LOCALAPPDATA%\VeritasCue\jobs\{jobId}\` with atomic JSON stage artifacts.

## Spike Results

### M2 Spike — `yt-dlp` `--js-runtimes` & `deno.exe` (2026-12-20)
- Tested `yt-dlp` `2026.12.12` with `deno` `2.9.9` in `tools/`.
- Confirmed `--js-runtimes RUNTIME[:PATH]` is the exact supported flag syntax (specifically `--no-js-runtimes --js-runtimes deno:<abs-path-to-deno.exe>`). No JS-runtime warning was emitted.
- Note: Passing `--no-progress` suppresses `[download] XX.X%` progress lines; to support progress reporting (SPEC 6.9) alongside `--print-json`, `YtDlpService` uses `--newline` (without `--no-progress`), parses `[download] <pct>%` from stderr/stdout, and extracts the JSON metadata object from stdout.
- Unauthenticated YouTube requests from this IP returned `Sign in to confirm you're not a bot.` — confirming the importance of mapping this error cleanly in `YtDlpService` (SPEC 6.3) and supporting optional `--cookies-from-browser` / `--cookies` in future settings if needed.

### M3 Spike — `Whisper.net` 1.9.6 Token Timestamps, `U+FFFD` Guard & Language Detection (2026-12-20)
- Inspected `Whisper.net 1.9.6` API and ran end-to-end transcription with `ggml-large-v3-turbo-q5_0.bin` (CPU runtime).
- `WhisperToken.Start` and `WhisperToken.End` are `long` centisecond fields (`* 0.01` s); `SegmentData` exposes `NoSpeechProbability` and `Tokens`.
- `WhisperProcessor.DetectLanguageWithProbability(ReadOnlySpan<float>, ["bg", "en"])` natively restricts detection to `{bg, en}` and reuses a single lightweight `WhisperProcessor` across chunks.
- `WordAssembler` checks every non-special token and assembled word for `U+FFFD` (split multi-byte Cyrillic BPE tokens) and falls back to NFC-normalized segment text with proportional character-count timestamp distribution (verified by unit test with a split-Cyrillic fixture).
- `WhisperFactoryProvider` caches `WhisperFactory` per model path so model loading (~547 MB) happens once per process.
- **Real-sample verification (`AutoCodeSwitch`, `ggml-large-v3-turbo-q5_0.bin`, CPU):**
  - `samples/bg.mp4` (`120.033 s`, `h264 1872x1080`, `aac 44.1 kHz`):
    - Raw tokens / `U+FFFD` tokens: `931` / `0`; `WordAssembler` UTF-8 fallback triggered `0 / 33` segments.
    - Detected language: `bg`, `languageShare = { "bg": 1.0 }`, `codeSwitchingDetected = false` (`33` segments, `380` words).
    - 10-word audio spot-check across 0–120 s: `10/10` within `±0.3 s` (`9/10` exact inside `[startSec..endSec]`, `1/10` `'някаква'` within `±0.3 s`).
    - CPU real-time factor: `0.946x` transcription-only (`113.57 s` / `120.00 s`); `0.956x` end-to-end `vcue analyze` (`114.72 s`).
  - `samples/en.webm` (`120.008 s`, `av1 1920x1080`, `opus 48 kHz`):
    - Raw tokens / `U+FFFD` tokens: `473` / `0`; `WordAssembler` UTF-8 fallback triggered `0 / 30` segments.
    - Detected language: `en`, `languageShare = { "en": 1.0 }`, `codeSwitchingDetected = false` (`30` segments, `369` words).
    - 10-word audio spot-check across 0–120 s: `10/10` within `±0.3 s` (`8/10` exact inside `[startSec..endSec]`, `2/10` rapid words within `±0.3 s`).
    - CPU real-time factor: `0.771x` transcription-only (`92.49 s` / `119.99 s`); `0.792x` end-to-end `vcue analyze` (`95.09 s`).

### M3.5 Spike — `org.k2fsa.sherpa.onnx` 2.0.4 Diarization Models & Clustering Threshold (2026-12-20)
- Verified `org.k2fsa.sherpa.onnx` `2.0.4` (`net10.0` managed assembly + `org.k2fsa.sherpa.onnx.runtime.win-x64` native runtime): `sherpa-onnx-c-api.dll` and `onnxruntime.dll` are copied directly to the `win-x64` output directory.
- Verified `OfflineSpeakerDiarization.ProcessWithCallback` fires per-chunk progress callbacks (`0` return continues processing).
- Tested `pyannote-segmentation-3-0.onnx` (`WindowShiftRatio=0.1`, `MinDurationOn=0.3`, `MinDurationOff=0.5`, `NumThreads=6`, `NumClusters=-1` auto) on all 4 real clips in `samples/`, comparing `wespeaker_en_voxceleb_resnet34.onnx` vs `nemo_en_titanet_small.onnx` across thresholds `{0.4, 0.5, 0.6, 0.7}`:

| Model | Clip | Truth | t=0.4 | t=0.5 | t=0.6 | t=0.7 | RTF (CPU) |
|-------|------|-------|-------|-------|-------|-------|-----------|
| `wespeaker_en_voxceleb_resnet34` | `bg.mp4` (120 s) | 1 | 1 | 1 | 1 | **1** | 0.052–0.065x |
| `wespeaker_en_voxceleb_resnet34` | `en.webm` (120 s) | 1 | 1 | 1 | 1 | **1** | 0.053–0.062x |
| `wespeaker_en_voxceleb_resnet34` | `bg-multiple.mp4` (300 s) | 3 | 18 | 9 | 7 | **3** | 0.048–0.057x |
| `wespeaker_en_voxceleb_resnet34` | `en-multiple.mp4` (300 s) | 9 | 5 | 2 | 2 | 2 | 0.056–0.068x |
| `nemo_en_titanet_small` | `bg.mp4` (120 s) | 1 | 2 | 1 | 1 | 1 | 0.043–0.044x |
| `nemo_en_titanet_small` | `en.webm` (120 s) | 1 | 1 | 1 | 1 | 1 | 0.042–0.043x |
| `nemo_en_titanet_small` | `bg-multiple.mp4` (300 s) | 3 | 21 | 12 | 9 | 4 | 0.038–0.040x |
| `nemo_en_titanet_small` | `en-multiple.mp4` (300 s) | 9 | 4 | 2 | 2 | 2 | 0.045–0.046x |

- **Findings:**
  - `wespeaker_en_voxceleb_resnet34` never over-split single-speaker clips (`1/1` at all thresholds) and at **`Threshold = 0.7`** matched `bg-multiple.mp4` (`3/3` speakers, 59 turns: `149.9 s`, `130.0 s`, `40.8 s`) identically to fixed `--speakers 3`. `nemo_en_titanet_small` consistently over-split Bulgarian (`4` at `t=0.7`, `12` at `t=0.5`, and `2` on single-speaker `bg.mp4` at `t=0.4`).
  - On `en-multiple.mp4` (9 people in English), pyannote segmentation produced only 3 continuous speech segments (`1.03–27.52`, `28.90–50.44`, `53.20–300.05`) due to continuous/overlapping panel audio, yielding 2 clusters for `t >= 0.5`; passing `--speakers N` or cleaner turn-taking interviews is recommended for crowded panels.
  - Note: No two-person interview clip was present in `samples/` during the spike; once added, it can be verified directly with `vcue analyze`.
- **Chosen defaults:** `pyannote-segmentation-3-0.onnx` + `wespeaker_en_voxceleb_resnet34.onnx`, `DiarizationThreshold = 0.7`, `MinDurationOnSec = 0.3`, `MinDurationOffSec = 0.5`, `WindowShiftRatio = 0.1`.

## Pending Spikes

- [x] **M2 Spike:** Verified `yt-dlp --js-runtimes deno:<path>` syntax and error behavior.
- [x] **M3 Spike:** Verified `Whisper.net 1.9.6` token fields, `{bg, en}` language detection, and `U+FFFD` fallback guard.
- [x] **M3.5 Spike:** Verified `org.k2fsa.sherpa.onnx` 2.0.4 native runtime, compared `wespeaker_en_voxceleb_resnet34` vs `nemo_en_titanet_small` across thresholds `{0.4..0.7}`, and selected `wespeaker_en_voxceleb_resnet34` + `Threshold = 0.7`.
- [x] **M6 Spike (2026-12-20):** Evaluated local Ollama models (`qwen3.5:9b`, `qwen3:8b`, `qwen3.5:4b`) via `vcue eval` on the 20 synthetic bg/en fixtures in `tests/fixtures/eval/` (10 bg + 10 en, including negative controls for pro-drop, double negation, renarrative about others, fillers/code-switching, single softener, generic "you", historical present, and strong opinion), with `/api/chat`, `"think": false`, `temperature: 0`, `num_ctx: 8192`:
  - **`qwen3.5:4b` (CHOSEN DEFAULT):** Overall **0.88 precision / 0.70 recall (F1 0.78)** — BG **0.80 / 0.80** (4 TP, 1 FP on single softener, 1 FN on `tenseShift`), EN **1.00 / 0.60** (3 TP, 0 FP, 2 FN on `pronounShift`/`tenseShift`), elapsed 54.7 s (~2.7 s/window). Passes both the overall recall ≥ 0.4 and BG precision ≥ 0.6 criteria (§5.6), with zero false positives on pro-drop, double negation, or renarrative-about-others.
  - **`qwen3.5:9b`:** Overall 0.63 precision / 0.50 recall (F1 0.56) — BG 0.50 / 0.60 (3 TP, 3 FP, 2 FN), EN 1.00 / 0.40 (2 TP, 0 FP, 3 FN), elapsed 73.3 s.
  - **`qwen3:8b`:** Overall 0.46 precision / 0.60 recall (F1 0.52) — BG 0.33 / 0.60 (3 TP, 6 FP across BG negatives, 2 FN), EN 0.75 / 0.60 (3 TP, 1 FP, 2 FN), elapsed 66.2 s.
  - **Decision:** Set `LlmOptions.Model` default to `qwen3.5:4b` with `Think = false`, `NumCtx = 8192`, `Temperature = 0.0`, `KeepAlive = "10m"`. Keep LLM enabled for both `en` and `bg` (since `qwen3.5:4b` achieved 0.80 BG precision on synthetic controls). Note that `tenseShift` had 0/2 recall across all ≤ 9B models.
- [x] **M6 Expanded Eval (2026-12-20):** Expanded `tests/fixtures/eval/` to 60 Pass A fixtures (15 bg + 15 en positives across formal/casual/meeting registers, 15 bg + 15 en negatives) + 24 multi-window Pass B+C contradiction fixtures (6 bg + 6 en positives, 6 bg + 6 en negatives). Fixed `HttpClient.Timeout = Timeout.InfiniteTimeSpan` so `OllamaClient`'s per-call timeout governs long inference. Results (`think=false`, `num_ctx=8192`, `temperature=0`):
  - **`qwen3.5:4b` (KEPT AS DEFAULT):**
    - Pass A (60 windows, 141.7 s, **2.36 s/win**): Overall **13 TP / 5 FP / 17 FN** (0.72 prec / 0.43 rec / 0.54 F1); BG **7 TP / 3 FP / 8 FN** (0.70 / 0.47); EN **6 TP / 2 FP / 9 FN** (0.75 / 0.40). Per-category: Deflection 4/3/2, Evasive 2/0/4, Hedging 6/2/0, PronounShift 1/0/5, TenseShift 0/0/6.
    - Pass B+C Contradictions (48 windows, 145.3 s, **3.03 s/win**): Overall **6 TP / 0 FP / 6 FN** (**1.00 prec** / 0.50 rec / 0.67 F1); BG **2 TP / 0 FP / 4 FN** (1.00 / 0.33); EN **4 TP / 0 FP / 2 FN** (1.00 / 0.67).
    - Combined (84 fixtures): **19 TP / 5 FP / 23 FN** (**0.79 prec** / 0.45 rec / 0.58 F1).
  - **`qwen3.5:9b`:**
    - Pass A (60 windows, 165.1 s, **2.75 s/win**): Overall **12 TP / 3 FP / 18 FN** (0.80 prec / 0.40 rec / 0.53 F1); BG **7 TP / 3 FP / 8 FN** (0.70 / 0.47); EN **5 TP / 0 FP / 10 FN** (1.00 / 0.33). Per-category: Deflection 1/1/5, Evasive 5/0/1, Hedging 6/1/0, PronounShift 0/1/6, TenseShift 0/0/6.
    - Pass B+C Contradictions (48 windows, 322.5 s, **6.72 s/win**): Overall **12 TP / 11 FP / 0 FN** (0.52 prec / 1.00 rec / 0.69 F1); BG **6 TP / 5 FP / 0 FN** (0.55 / 1.00); EN **6 TP / 6 FP / 0 FN** (0.50 / 1.00).
    - Combined (84 fixtures): **24 TP / 14 FP / 18 FN** (0.63 prec / 0.57 rec).
  - **`qwen3:8b`:**
    - Pass A (60 windows, 227.6 s, **3.79 s/win**): Overall **17 TP / 21 FP / 13 FN** (0.45 prec / 0.57 rec / 0.50 F1); BG **9 TP / 15 FP / 6 FN** (0.38 / 0.60); EN **8 TP / 6 FP / 7 FN** (0.57 / 0.53). Per-category: Deflection 5/1/1, Evasive 6/4/0, Hedging 6/13/0, PronounShift 0/0/6, TenseShift 0/3/6.
    - Pass B+C Contradictions (48 windows, 370.6 s, **7.72 s/win**): Overall **12 TP / 13 FP / 0 FN** (0.48 prec / 1.00 rec / 0.65 F1); BG **6 TP / 7 FP / 0 FN** (0.46 / 1.00); EN **6 TP / 6 FP / 0 FN** (0.50 / 1.00).
    - Combined (84 fixtures): **29 TP / 34 FP / 13 FN** (0.46 prec / 0.69 rec).
  - **Decision:** Keep `qwen3.5:4b` as default — highest combined precision (0.79 vs 0.63 / 0.46), zero false positives on contradictions (1.00 prec / 0.50 rec), BG Pass A precision ≥ 0.60 (0.70), and fastest runtime (2.36 s/win Pass A, 3.03 s/win Pass B+C).
- [x] **M7.5 Spike — Whisper Disfluency / Filler Cue Prompt Test (2026-12-21):** Tested `ggml-large-v3-turbo-q5_0.bin` (CPU, 6 threads) on the first 60 s of 3 real clips (`bg.mp4`, `bg-multiple.mp4`, `en.webm`) comparing baseline prompt, filler initial prompt (BG `"Ами, ъъъ, такова, значи, ммм… Това е интервю на български език."`; EN `"Um, uh, er, like, you know, I mean…"`), and filler prompt + `WithoutSuppressBlank()`:
  - `bg-single-60s`: baseline `14 segs / 198 words / 0 strict / 0 cons / 0 multi`; filler-prompt `14 / 198 / 0 / 0 / 0`; filler-prompt + no-suppress-blank `14 / 198 / 0 / 0 / 0` (~30.3 s).
  - `bg-multi-60s`: baseline `15 segs / 105 words / 1 strict / 0 cons / 0 multi`; filler-prompt `15 / 144 / 1 / 0 / 0`; filler-prompt + no-suppress-blank `15 / 144 / 1 / 0 / 0` (~29.6 s).
  - `en-single-60s`: baseline `10 segs / 182 words / 0 strict / 0 cons / 1 multi`; filler-prompt `12 / 184 / 0 / 0 / 1`; filler-prompt + no-suppress-blank `12 / 184 / 0 / 0 / 1` (~28.9 s).
  - Prompt leakage (`t < 5 s`): `0` across all runs; low-prob filler hallucinations (`p < 0.35`): `0`.
  - Acoustic fallback (150–600 ms voiced VAD runs, F0 flat ±10 %, no overlapping transcript word) detected `2` unlabelled hesitation candidates on `en-single-60s` and `0` on the two `bg` clips.
  - **Decision:** Whisper (`large-v3-turbo-q5_0`) drops non-lexical filled pauses (`ъъъ/ммм/um/uh`) regardless of initial prompt or `WithoutSuppressBlank()`, and changing the BG initial prompt altered multi-speaker word counts (`105 → 144`) without recovering any extra disfluencies. Therefore: keep the clean Whisper prompt unchanged, run lexicon-based filler detection (`CueCategory.Filler`, `CueSource.Lexicon`) on transcribed words with conservative syntactic gating on `нали`/`like`/`значи`, and enable the acoustic fallback (`filler?`, confidence `0.4`) for unlabelled flat-F0 voiced hesitations (150–600 ms, VAD speech, F0 within ±10 % of median). Document the Whisper disfluency limitation and acoustic fallback in the Markdown report's Method Notes.
- [x] **M8 Vision CPU Benchmark (2026-12-25):** Ran `VeritasCue.Vision` (`FrameSampler` at 5 fps using `PosMsec` + `Grab()` frame skipping, `FaceDetectorYN` YuNet resized to max 640 px, `FacemarkLBF` 68 landmarks on padded face ROI, `HeadPoseEstimator` SolvePnP, `GazeEstimator`, `BlinkDetector`, `VisionCueDetector`) on a 300.0 s (5 min) 1920×1080 multi-face clip on CPU:
  - **Runtime:** `16.91 s` wall time for `300.03 s` media → **RTF = 0.056×** (~17.7× real-time on CPU), `1,200` sampled frames, `FaceCoverage = 1.000`, quality flags `MultipleFaces, SubjectUncertain`.
  - **Decision:** Keep default `VisionOptions.SampleFps = 5.0` and `MaxDetectionDimension = 640` — provides sub-20 s CPU processing on 5-min 1080p video without blocking the UI.
- [x] **M8 Vision Follow-Up — 4-Clip Benchmark, Actual Effective FPS & Dense Blink Tracking (2026-12-25):** The prior M8 benchmark (`b77b581`) was run on `en-multiple.mp4` (not `bg-multiple.mp4`). Added `vcue vision-bench <files...>`, actual realized `EffectiveSampleFps` / `BlinkSampleFps` reporting, dense eye-ROI blink tracking (`BlinkSampleFps = 15.0`, half-frame tolerance so 16 fps sources sample at 16 fps without re-running YuNet), `minRun = 2` consecutive sub-threshold samples, `< 10 fps` blink-cue disable guard (`"Blink rate unreliable at this frame rate"`), and `MinFaceSizePx = 40` + aspect-ratio (`0.45..2.20`) sanity filtering. CPU benchmark across all 4 clips (`vcue vision-bench`):
  - `bg.mp4` (120.03 s, 1872×1080, 30 fps): eff `5.00 fps` (601 frames), blink `15.00 fps` (1,801 EAR samples, 3 blinks), `FaceCoverage = 1.000`, faces/frame `0/601/0/0`, median box `112.6×148.8 px`, median score `0.919`, flags `[Ok]`, `12.75 s` (**RTF 0.106×**).
  - `en.webm` (120.00 s, 1920×1080, 24 fps): eff `4.80 fps` (576 frames), blink `14.40 fps` (942 EAR samples, 10 blinks), `FaceCoverage = 0.545`, faces/frame `262/314/0/0`, median box `314.4×454.8 px`, median score `0.940`, flags `[Ok]`, `18.25 s` (**RTF 0.152×**).
  - `bg-multiple.mp4` (300.00 s, 1920×1080, 16 fps, no faces): eff `4.00 fps` (1,200 frames), blink `16.00 fps` (0 EAR samples, 0 blinks), `FaceCoverage = 0.000`, faces/frame `1200/0/0/0`, flags `[NoFace]`, `12.25 s` (**RTF 0.041×**).
  - `en-multiple.mp4` (300.00 s, 1920×1080, 16 fps): eff `4.00 fps` (1,200 frames), blink `16.00 fps` (4,800 EAR samples, 0 blinks), `FaceCoverage = 1.000`, faces/frame `0/0/0/1200`, median box `90.7×122.3 px`, median score `0.901`, flags `[MultipleFaces, SubjectUncertain]`, `26.79 s` (**RTF 0.089×**).
  - **Decision:** Keep dual-rate sampling (`SampleFps = 5.0`, `BlinkSampleFps = 15.0`) — CPU RTF stays `0.041–0.152×` across all 4 clips, no-face clip has `0.000` coverage with zero false positives, and `vision.json` now records actual realized `SampleFps` and `BlinkSampleFps`.
- **M8 adaptive blink calibration (`vcue vision-bench`):**
  - Replaced fixed `EAR < 0.21` with per-subject adaptive threshold (`baseline median EAR × 0.78`, clamped `[0.12, 0.26]`) plus local 1 s rolling median drop ratio (`>= 18%` at nadir, `>= 8%` on shoulders) and unimodal/small-face disable guard (`"Blink detection disabled (face too small / eyes not resolvable)"`).
  - Per-clip results (aggregate numbers only):
    - `samples/bg.mp4`: SubjectFaceHeight `148.8 px`, EAR `median=0.3330 p5=0.2474 p95=0.4184 min=0.1512`, adaptive thr `0.2597` → **26 blinks (`13.0/min` over 120.0 s)** (was `1.5/min`).
    - `samples/en.webm`: SubjectFaceHeight `454.8 px`, EAR `median=0.2850 p5=0.2052 p95=0.3780 min=0.1132`, adaptive thr `0.2269` → **18 blinks (`16.5/min` over 65.4 s)** (was `9.2/min`).
    - `samples/bg-multiple.mp4`: `FaceCoverage 0.000`, `[NoFace]`.
    - `samples/en-multiple.mp4`: SubjectFaceHeight `141.7 px`, EAR `median=0.3808 p5=0.2959 p95=0.4609 min=0.1849`, adaptive thr `0.2600` → 5 blinks (`1.0/min` over 300.0 s), unimodal/unresolvable guard triggers `"Blink detection disabled (face too small / eyes not resolvable)"` and disables blink cues.
- [x] **M9.2 Performance Pass — Physical-Core Whisper Threading & Adaptive Vision Sampling (2026-12-25):**
  - **Host CPU:** AMD Ryzen 5 9600 (6 physical cores, 12 logical processors). `PhysicalCoreDetector` uses Win32 `GetLogicalProcessorInformationEx(RelationProcessorCore)` (fallback `Environment.ProcessorCount / 2`) with a configurable cap in Settings (`WhisperMaxThreads`).
  - **Transcribe RTF (`ggml-large-v3-turbo-q5_0.bin`, `AutoCodeSwitch`, CPU, `vcue transcribe-bench`):**
    - `samples/bg.mp4` (`120.00 s`): before `0.946×` (`113.57 s`, `ProcessorCount / 2 = 6` threads) → after `0.953×` (`114.41 s`, `PhysicalCoreDetector = 6` threads).
    - `samples/en.webm` (`119.99 s`): before `0.771×` (`92.49 s`, `6` threads) → after `0.790×` (`94.77 s`, `6` threads).
    - Note: On this symmetric 2-way SMT CPU (`12 / 2 == 6`), effective thread count is identical (`6`); non-SMT and hybrid P+E CPUs now resolve exact physical cores rather than `ProcessorCount / 2`, and users can lower the cap in Settings.
  - **Vision RTF (`VisionOptions`: `SampleFps = 5.0`, `IdleSampleFps = 1.0`, `NoFaceIdleThresholdSec = 5.0`, `BlinkSampleFps = 15.0`, time-weighted `FaceCoverage`, `vcue vision-bench`):**
    - `samples/bg.mp4` (`120.03 s`, `FaceCoverage = 1.000`): before `0.098×` (`11.79 s`, `601` frames, `26` blinks / `13.0/min`, `8` cues) → after `0.096×` (`11.48 s`, `601` frames, `26` blinks / `13.0/min`, `8` cues).
    - `samples/en.webm` (`120.00 s`, `FaceCoverage = 0.545`): before `0.137×` (`16.38 s`, `576` frames, `18` blinks / `16.5/min`, `3` cues) → after `0.122×` (`14.62 s`, `388` frames [`-32.6%`], `FaceCoverage = 0.545`, `18` blinks / `16.5/min`, `3` cues).
    - `samples/bg-multiple.mp4` (`300.00 s`, `FaceCoverage = 0.000`): before `0.055×` (`16.43 s`, `1,200` frames) → after `0.013×` (`4.03 s`, `315` frames [`-73.8%`], `4.1×` faster).
- [x] **M9.3 GPU Whisper — CUDA 12 vs CUDA 13 & Vulkan Benchmark (2026-12-25):**
  - **CUDA target verification:** `Whisper.net.Runtime.Cuda` `1.9.6` targets **CUDA 13**, which dropped native support for NVIDIA Pascal (`sm_61`, e.g., GTX 1070). Switched central package & build switch to **`Whisper.net.Runtime.Cuda12`** (`1.9.6`, targets CUDA 12 `>= 12.4.1`, supports Pascal `sm_61+`). Build switch is `-p:WhisperGpu=Vulkan|Cuda12|None` (default `None` for CI).
  - **Host GPU:** NVIDIA GeForce GTX 1070 8 GB (driver `582.78`, Vulkan `1.4.312`) + AMD Radeon iGPU (Vulkan `1.4.315`); no CUDA 12 Toolkit installed on host.
  - **Benchmarks (`vcue transcribe-bench`, `ggml-large-v3-turbo-q5_0.bin`, `AutoCodeSwitch`, 6 threads):**
    - **CPU (`-p:WhisperGpu=None`, `--device cpu`):**
      - `samples/bg.mp4` (`120.00 s`): `Runtime=CPU`, `33` segments, `380` words, `0` U+FFFD, `121.12 s`, **RTF `1.009×`**.
      - `samples/en.webm` (`119.99 s`): `Runtime=CPU`, `30` segments, `369` words, `0` U+FFFD, `98.48 s`, **RTF `0.821×`**.
    - **Vulkan (`-p:WhisperGpu=Vulkan`, `--device vulkan`, no CUDA Toolkit required):**
      - `samples/bg.mp4` (`120.00 s`): `Runtime=Vulkan`, `33` segments, `379` words, `0` U+FFFD, `20.55 s`, **RTF `0.171×`** (`5.9×` faster than CPU).
      - `samples/en.webm` (`119.99 s`): `Runtime=Vulkan`, `30` segments, `369` words, `0` U+FFFD, `13.83 s`, **RTF `0.115×`** (`7.1×` faster than CPU).
    - **CUDA 12 (`-p:WhisperGpu=Cuda12`, `--device cuda`, no CUDA 12 Toolkit installed on host):**
      - `samples/bg.mp4` (`120.00 s`): `Runtime=CPU (fallback)`, `33` segments, `380` words, `0` U+FFFD, `120.42 s`, **RTF `1.004×`**; quality note `"Whisper CUDA runtime unavailable; fell back to CPU."`
      - `samples/en.webm` (`119.99 s`): `Runtime=CPU (fallback)`, `30` segments, `369` words, `0` U+FFFD, `99.42 s`, **RTF `0.829×`**; quality note `"Whisper CUDA runtime unavailable; fell back to CPU."`
  - **Decision:** Vulkan is the recommended zero-prerequisite GPU build (`-p:WhisperGpu=Vulkan`) for GTX 1070 / AMD / Intel GPUs (`5.9–7.1×` speedup, equivalent transcripts with `0` U+FFFD); `-p:WhisperGpu=Cuda12` is available for machines with CUDA 12 Toolkit installed; runtime selection (`Auto / CPU / Vulkan / CUDA`) always falls back to CPU with a quality note on failure and never crashes.
- [x] **M9.4 Face↔Speaker Linking via Inner-Lip Aperture Motion (2026-12-25):**
  - Implemented `MultiFaceTracker` and `FaceSpeakerLinker` in `VeritasCue.Vision`: tracks all faces spatially across sampled frames, computes normalized inner-lip aperture (`60..67` iBUG landmarks) local std-dev in a `±0.5 s` window, correlates with each diarized speaker's non-overlap speech turns (Pearson `r >= 0.15`, clear margin `>= 0.05` over second-best speaker), and performs one-to-one assignment (ambiguous/silent tracks left unlinked).
  - When `subjectSpeaker` links to a face track, both Vision cues and Face Cam follow that track and `SubjectUncertain` is cleared; when linking fails on multi-face clips, `SubjectUncertain` and its quality note remain.
  - **Benchmark on `samples/en-multiple.mp4` (`300.00 s`, `1920×1080`, `16 fps`, `vcue vision-bench --link-speakers`, numbers only):**
    - `RTF = 0.111×` (`33.14 s`), `FaceCoverage = 1.000`, `FaceTracks = 4`, `LinkedTracks = 1`, `subjectSpeaker = S2`.
    - Link: `F3 -> S2` (`r = 0.4102`, `1,200` samples, `300.0 s` visible). Unambiguous link resolved the subject face (`SubjectFaceHeight` shifted from `141.7 px` heuristic to `115.9 px` linked track `F3`) and cleared `SubjectUncertain`.
- [x] **M9.4 follow-up — Link Reliability, Dense Lip Signal, Active Speaker (2026-12-28):**
  - **Problem:** manual review of `samples/en-multiple.mp4` showed `F3 -> S2` (`r = 0.41`) was the wrong face.
  - **Likely cause:** auto diarization returns `S2` as a single `247 s` turn (`S1`: 2 turns, `48 s`). "S2 is talking" is then a step function of time, so slow drift in any face can correlate with it. Only `1` of the ten 30 s chunks contains an on/off change usable as evidence for `S2`.
  - **Reliable link:** `r >= 0.30`, margin `>= 0.10` over the second-best speaker, and the same face best in `>= 70 %` of 30 s chunks, with at least `3` such chunks. Clips under about 90 s therefore never get a reliable link. Weaker matches (`r >= 0.15`, margin `>= 0.05`) are stored in `vision.json` as hints and never select a face.
  - **Lip signal:** inner-lip aperture for every track on the dense blink stream, high-passed (0.7 s moving mean), lightly smoothed, RMS over `±0.5 s`, clipped at p95. Tracks match on predicted positions so ids do not swap when faces cross. Track ids are not reset at scene cuts (known limitation).
  - **Active speaker Face Cam:** reliably linked face of the current speaker, else a face with clearly highest lip motion (`>= 1.5×` its own median and `>= 1.4×` the next face), else a "Speaker not on screen" placeholder. Spans under `0.7 s` are removed; pauses up to `2 s` keep the face.
  - **Benchmark (`vcue vision-bench samples/en-multiple.mp4 --link-speakers`, numbers only):**
    - Before: `33 s` (RTF `0.11×`), 1 link used for the subject (`F3 -> S2`, `r = 0.41`), `SubjectUncertain` cleared.
    - After: `56 s` (RTF `0.19×`), 0 reliable links, 2 hints, `SubjectUncertain` kept.
    - Tracks (best r / second r / visible / chunk wins): `F1` `0.01 / -0.03 / 300.0 s / 0 of 2`; `F2` `0.19 / -0.17 / 300.0 s / 2 of 2`; `F3` `0.45 / -0.47 / 300.0 s / 1 of 1`; `F4` `0.10 / -0.11 / 298.8 s / 0 of 1`.
    - Active-speaker mode: a face for `80 s` of `300 s` (lip motion only), placeholder otherwise. Whether those faces are right has not been checked against the video.
- [x] **M9.4 follow-up — Shot Cuts End Face Tracks (2026-12-28):**
  - **Finding:** in `samples/Two-cut.mp4` one track (`F3`, `102 s`) ran through the transitions at about `17.3 s`, `17.8 s` and `110.9 s` (largest box jump `148 px`). This supersedes the "track ids are not reset at scene cuts" limitation above.
  - **Detector:** `ShotCutDetector` compares consecutive decoded frames (4×4 grid, earth mover's distance of B/G/R values). A cut scores `>= 0.10` and `>= 3×` the recent average. Hard cuts scored `0.11–0.67`; the highest score in `bg.mp4` (no cuts reported) was `0.079`. A transition lasting several frames can be reported as more than one cut.
  - **Effect of a cut:** all face tracks end and get new ids, the subject heuristic forgets its last position, and Face Cam smoothing, lookup and overlay never use samples from the other shot. One speaker may now be linked to several tracks, provided they never overlap in time. Cut times are stored as `shotCuts` in `vision.json`.
  - **Benchmark (`--link-speakers`, before → after):** `Two-cut.mp4` `7 → 8` tracks, `12` cuts, `17 → 20 s`; `en-multiple.mp4` `4 → 4` tracks, `0` cuts, `56 → 63 s`. Reliable links stay `0` in both.
  - **Not explained by cuts:** after splitting, the main `Two-cut.mp4` track still covers `95 s` without a cut and still matches neither speaker (`r = 0.05`).
- [x] **M9.4 follow-up — Link Evidence from Speech Starts and Stops (2026-12-28):**
  - **Change:** the "at least `3` chunks of 30 s" rule is replaced. A reliable link now needs lip activity to rise when the speaker starts, or fall when they stop, at `>= 4` on-screen transitions and at `>= 70 %` of all of them (up to `2 s` compared on each side). `r >= 0.30`, margin `>= 0.10` and the best face in `>= 70 %` of 30 s chunks still apply. Shots under 90 s can now be linked.
  - **Links apply per shot:** the linked face is used only in the shots where the link was made; other shots keep the heuristic face. `SubjectUncertain` is cleared only when `>= 80 %` of face frames come from the link. Without this, one 54 s link on `bg-multiple-2.mp4` reduced face coverage from `0.929` to `0.113` and vision cues to `0`.
  - **Benchmark (`vcue vision-bench --link-speakers`, reliable links before → after):**
    - `bg-multiple-2.mp4` (auto and `--speakers 3`): `0 → 1`: `F4`, `r = 0.47`, second `-0.20` (auto) / `-0.34` (3 speakers), chunk wins `2 of 2`, transitions `8 of 10`, visible `54.6 s`. Confirmed by the maintainer against the video (2026-12-28).
    - `en-multiple.mp4`: `0 → 0`; the wrong `F3 -> S2` has `1` transition.
    - `Two-cut.mp4`: `0 → 0`; no candidate has more than `1` agreeing transition.
  - The `4` / `70 %` limits were chosen before measuring and are checked on these three clips only.
- [x] **M10 Packaging — One Zip with CPU and Vulkan Whisper (2026-12-28):**
  - **Side-by-side runtimes work:** `Whisper.net.Runtime` lands in `runtimes/win-x64/` and `Whisper.net.Runtime.Vulkan` in `runtimes/vulkan/win-x64/`, so both ship in one package. From the unzipped package, `--device auto` loads Vulkan and `--device cpu` loads CPU. The existing Auto order (Cuda12, Cuda, Vulkan, Cpu) is kept: the CUDA libraries are not in the package, so Auto means Vulkan, then CPU.
  - **Check (10.8 s synthetic speech clip, GTX 1070 host, model load included):** Vulkan `2.7–5.4 s`, CPU `19.1 s`, same segment and word counts.
  - **Shared folder:** Cli and App are published separately and the App is copied last, because the desktop runtime has full versions of files such as `WindowsBase.dll` that the plain runtime only has as facades.
  - **Size:** natives for other platforms (Linux, macOS, x86, ARM64) are removed: `303.9 → 180.3 MB` zipped, `1,663 → 795` files, `425.3 MB` unpacked.
  - **`setup.ps1` now runs on Windows PowerShell 5.1:** the first-run dialog falls back to `powershell.exe` when `pwsh` is absent, which the former `#Requires -Version 7.2` would have refused.
  - **Model licenses:** the source repository of `lbfmodel.yaml` states no license (the earlier "BSD-style" note was not supported by it). It is only downloaded by `setup.ps1`, never redistributed.
- [x] **Dependencies — Keep `Serilog.Extensions.Hosting` on 10.0.0 (2026-12-30):**
  - **Why:** `docs/spec/02-stack.md` requires `Microsoft.Extensions.*` 10.0.x to stay aligned with the `.NET 10` runtime. Dependabot PR #4 (`Serilog.Extensions.Hosting` 11.0.1) was closed and major bumps are ignored in `.github/dependabot.yml`.
  - **Package mix observed with 11.0.1:** lifts 10 `Microsoft.Extensions.*` packages to `11.0.0` (including `DependencyInjection`, `Logging`, `Options`, `Primitives`), while `Microsoft.Extensions.Hosting` and 18 other `Microsoft.Extensions.*` packages stay on `10.0.16`.
  - **Windows verification (detached worktree at `319d834` with 11.0.1):** Release build succeeded with 0 warnings; all 197 unit tests (`Category!=Integration`) passed (`Core`: 122, `Acoustics`: 29, `Reporting`: 21, `App`: 15, `Llm`: 10); `VeritasCue.App` launched, opened the main window and first-run setup dialog, and wrote to `%LOCALAPPDATA%\VeritasCue\logs\vcue-20261230.log` with no exceptions. The pin to `10.0.0` stands regardless.
