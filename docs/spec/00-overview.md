# veritas-cue spec — Overview, decisions, non-goals

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

> Audience: an AI coding agent (Antigravity) that will scaffold and build this repository.
> Rule for the agent: **follow this document literally**. Where it says MUST, do not substitute. Where it says "decide in spike", run the named spike and record the result in `docs/DECISIONS.md` before continuing.

**veritas-cue is a behavioral and linguistic cue analyzer, not a lie detector.** Every output the app shows MUST be phrased as "indicator / cue / inconsistency", never "lie / deception / guilty".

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

## 8. Non-goals (explicitly out of scope)
- Any "truth score", "deception probability/index", "stress index", 0–100 gauge, "calm/passed" state or single aggregated verdict number.
- Heart rate from video (rPPG), pupil diameter, or other physiological claims that cannot be measured reliably from compressed consumer video.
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
