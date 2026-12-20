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

## Pending Spikes

- [ ] **M2 Spike:** Verify `yt-dlp --js-runtimes` flag syntax and YouTube download with `tools/deno.exe`.
- [ ] **M3 Spike:** Verify whether `Whisper.net` 1.9.6 emits `U+FFFD` in Bulgarian token text and measure per-chunk language detection speed.
- [ ] **M6 Spike:** Evaluate local Ollama models (`gemma3:12b`, `qwen3:14b`, `qwen2.5:14b`) on the 20-window bg/en eval set and choose the default model.
