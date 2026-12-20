# veritas-cue
Local-first Windows desktop tool for behavioral and linguistic cue analysis in Bulgarian &amp; English videos. Powered by .NET 8, whisper.cpp, FFmpeg, and local LLMs (Ollama).

# Statement Consistency Analyzer

A local-first desktop analysis tool that processes video files and YouTube URLs in **Bulgarian (`bg`)** and **English (`en`)** to highlight speech hesitation, acoustic shifts, and linguistic inconsistencies.

> **Disclaimer:** This software is a **behavioral and linguistic cue analyzer**, not a lie detector. Changes in pitch, pauses, blinking, or phrasing often indicate stress, fatigue, nervousness, or cognitive load — **not definitive proof of deception**.

## Features
- **Input Support:** Local videos (`.mp4`, `.mov`, `.mkv`, `.webm`) and YouTube URLs via `yt-dlp`.
- **Bilingual Transcription:** Timestamped speech-to-text for Bulgarian and English using `whisper.cpp`.
- **Acoustic Cue Detection:** Baseline-relative tracking of speech rate, pauses, RMS energy, and pitch variance.
- **Linguistic Analysis:** Configurable LLM endpoint (supports **local Ollama** and cloud APIs) to flag potential contradictions, hedging, and topic deflection.
- **Report Export:** Save timestamped analysis results as JSON or Markdown.

## Architecture & Tech Stack
- **Core / Processing:** C/C++ (`whisper.cpp`, `FFmpeg`, optional `OpenCV`)
- **UI & Orchestration:** C# (.NET 8 WinForms/WPF) *or* pure C++ (Dear ImGui / Qt)
- **LLM Backend:** Local Ollama REST API or OpenAI/Anthropic-compatible endpoint

## Setup & Prerequisites
External binaries and model weights are excluded from Git. Place them in the corresponding folders before running:

1. **FFmpeg & yt-dlp:** Download `ffmpeg.exe` and `yt-dlp.exe` into `tools/`.
2. **Whisper Model:** Download a `whisper.cpp` GGML model (e.g., `ggml-medium.bin` or `ggml-large-v3-turbo.bin` for strong Bulgarian accuracy) into `models/`.
3. **LLM (Optional):** Install [Ollama](https://ollama.com/) locally and pull a model (e.g., `ollama pull qwen2.5:7b`).

## Build
### Option A: CMake (C/C++)
```bash
cmake -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build --config Release