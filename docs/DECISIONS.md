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

## Pending Spikes

- [x] **M2 Spike:** Verified `yt-dlp --js-runtimes deno:<path>` syntax and error behavior.
- [ ] **M3 Spike:** Verify whether `Whisper.net` 1.9.6 emits `U+FFFD` in Bulgarian token text and measure per-chunk language detection speed.
- [ ] **M6 Spike:** Evaluate local Ollama models (`gemma3:12b`, `qwen3:14b`, `qwen2.5:14b`) on the 20-window bg/en eval set and choose the default model.
