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
- **D9 — Diarization:** Out of MVP scope; single-subject assumption + user-selectable `SubjectRanges`.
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

## Pending Spikes

- [x] **M2 Spike:** Verified `yt-dlp --js-runtimes deno:<path>` syntax and error behavior.
- [x] **M3 Spike:** Verified `Whisper.net 1.9.6` token fields, `{bg, en}` language detection, and `U+FFFD` fallback guard.
- [ ] **M6 Spike:** Evaluate local Ollama models (`gemma3:12b`, `qwen3:14b`, `qwen2.5:14b`) on the 20-window bg/en eval set and choose the default model.
