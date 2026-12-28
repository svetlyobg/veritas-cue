# veritas-cue
Local-first Windows desktop tool for behavioral and linguistic cue analysis in Bulgarian &amp; English videos. Powered by .NET 10, whisper.cpp, FFmpeg, and local LLMs (Ollama).

# Statement Consistency Analyzer

A local-first desktop analysis tool that processes video files and YouTube URLs in **Bulgarian (`bg`)** and **English (`en`)** to highlight speech hesitation, acoustic shifts, and linguistic inconsistencies.

> **Disclaimer:** This software is a **behavioral and linguistic cue analyzer**, not a lie detector. Changes in pitch, pauses, blinking, or phrasing often indicate stress, fatigue, nervousness, or cognitive load — **not definitive proof of deception**.

## Features
- **Input Support:** Local videos (`.mp4`, `.mov`, `.mkv`, `.webm`) and YouTube URLs via `yt-dlp`.
- **Bilingual Transcription:** Timestamped (segment + word level) speech-to-text for Bulgarian and English using `whisper.cpp` (via `Whisper.net`), with automatic language detection and code-switching.
- **Acoustic Cue Detection:** Baseline-relative tracking of speech rate, pauses, RMS energy, and pitch (F0) variance.
- **Facial Cues (optional):** Blink rate, approximate gaze shifts and head movement via OpenCV.
- **Linguistic Analysis:** Configurable LLM endpoint (**local Ollama** by default, OpenAI-compatible or Anthropic APIs) to flag potential contradictions, hedging, evasive phrasing, and topic deflection.
- **Synced Review UI:** Embedded video player, color-coded timeline and clickable transcript.
- **Report Export:** Save timestamped analysis results as JSON or Markdown.

## Architecture & Tech Stack
- **UI & Orchestration:** C# (.NET 10 LTS, WPF)
- **Acoustic / DSP Analysis:** Pure C# DSP module (RMS energy, pauses, speech rate, pitch/FFT)
- **Transcription & Media:** `whisper.cpp` (via `Whisper.net` native wrapper) and `FFmpeg` / `yt-dlp`
- **Facial Cues (optional):** OpenCvSharp4
- **LLM Backend:** Local Ollama REST API (`/api/chat`) or OpenAI/Anthropic-compatible endpoint
- **No Python dependencies.**

Full technical specification: [`docs/SPEC.md`](docs/SPEC.md).

## Install (Windows 10/11, x64)
1. Download `veritas-cue-<version>-win-x64.zip` from [Releases](https://github.com/svetlyobg/veritas-cue/releases) and extract it to a folder you can write to (not `Program Files`). No .NET installation is needed.
2. Start `VeritasCue.App.exe`. On the first run the app lists the missing tools and models; **Run setup.ps1** downloads them (about 1 GB). You can also run the script yourself:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\setup.ps1
   ```
3. The command-line tool is in the same folder: `.\vcue.exe doctor` checks the installation, `.\vcue.exe --help` lists the commands.

The files are not code-signed, so Windows SmartScreen may show a warning. To check the download, compare `Get-FileHash <zip>` with the `.sha256` file from the release.

Transcription uses the graphics card through Vulkan when possible (NVIDIA, AMD or Intel) and falls back to the CPU. The device can be changed in Settings. CUDA is not in the package; build from source with `-p:WhisperGpu=Cuda12` if you need it.

## Tools & Models
External binaries and model weights are excluded from Git and from the release zip. Run `./setup.ps1` (Windows PowerShell 5.1 or PowerShell 7) to fetch them, or place them manually in the corresponding folders:

1. **FFmpeg, yt-dlp & Deno:** Download `ffmpeg.exe`, `ffprobe.exe`, `yt-dlp.exe` and `deno.exe` into `tools/`. Deno is required by `yt-dlp` for YouTube downloads.
2. **Whisper Model:** Download `ggml-large-v3-turbo-q5_0.bin` (~575 MB, recommended default for Bulgarian and English) into `models/whisper/`.
3. **LLM (Optional):** Install [Ollama](https://ollama.com/) locally and pull a model (e.g., `ollama pull qwen3.5:9b`). The app communicates via the `/api/chat` endpoint.

## Build
Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet restore
dotnet build -c Release
```

Run the console pipeline:
```powershell
dotnet run --project src/VeritasCue.Cli -- analyze .\samples\interview.mp4 --lang auto --format json,md
```

Run the desktop app:
```powershell
dotnet run --project src/VeritasCue.App
```

Build the release zip (CPU + Vulkan) into `publish/`; needs PowerShell 7.2+:
```powershell
./build/package.ps1 -Version 0.1.0
```
Pushing a tag such as `v0.1.0` runs `.github/workflows/release.yml`, which builds, tests, packages and creates the GitHub Release.

## License
MIT — see [LICENSE](LICENSE). Third-party components are listed in `THIRD-PARTY-NOTICES.md`.
