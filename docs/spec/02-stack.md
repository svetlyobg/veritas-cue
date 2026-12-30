# veritas-cue spec — Tech stack, packages, binaries (§2)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 2. Tech stack, NuGet packages, native binaries

### 2.1 Central package management

`Directory.Packages.props` (root) with `ManagePackageVersionsCentrally=true`. Versions below were the latest stable on NuGet on 2026‑12‑20; the agent MUST pin exactly these and not float.

| Package | Version | Used by |
|---------|---------|---------|
| `Whisper.net` | 1.9.6 | Transcription |
| `Whisper.net.Runtime` | 1.9.6 | Transcription (CPU, default) |
| `Whisper.net.Runtime.Cuda12` | 1.9.6 | Transcription (optional, build flag `-p:WhisperGpu=Cuda12`) |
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
| `System.Security.Cryptography.ProtectedData` | Framework (`Microsoft.WindowsDesktop.App`, `net10.0-windows`) | App (DPAPI for API keys; not a NuGet package in `Directory.Packages.props`) |
| `Serilog.Extensions.Hosting` | 10.0.0 | App, Cli |
| `Serilog.Sinks.File` | 8.0.0 | App, Cli |
| `System.CommandLine` | 3.0.1 | Cli |
| `org.k2fsa.sherpa.onnx` | 2.0.4 | Diarization (managed API; native win-x64 runtime comes with it — verify in M3.5 spike that `sherpa-onnx-c-api.dll` and `onnxruntime.dll` land in `runtimes/win-x64/native`) |
| `Microsoft.NET.Test.Sdk` | 18.13.0 | tests |
| `xunit` | 2.9.3 | tests |
| `xunit.runner.visualstudio` | 4.0.2 | tests |
| `FluentAssertions` | 8.12.1 | tests (note: v8 has a commercial license for non-OSS use; this repo is MIT/OSS — acceptable; otherwise use `Shouldly`) |

Rules:
- Use `Microsoft.Extensions.*` **10.0.x**, not 11.x, to stay aligned with the net10 runtime. Known exception: `Whisper.net` 1.9.6 pulls in `Microsoft.Extensions.AI.Abstractions` 11.1.0 transitively.
- Whisper GPU runtime selection is done in `VeritasCue.Transcription.csproj` with conditional `PackageReference` on `$(WhisperGpu)` (`None`, `Vulkan`, or `Cuda12`). Whisper.net picks the best available runtime at load time (`RuntimeOptions.RuntimeLibraryOrder`); `WhisperFactoryProvider.BuildRuntimeOrder` sets `Cuda12, Cuda, Vulkan, Cpu` for `Auto` (`Cuda12, Cuda, Cpu` for `Cuda`; `Vulkan, Cpu` for `Vulkan`; `Cpu` for `Cpu`).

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
- Runs on Windows PowerShell 5.1 and PowerShell 7 (`#Requires -Version 5.1`), because the app falls back to `powershell.exe` when `pwsh` is not installed. `-Pause` keeps the console open at the end (used by the app).

Licensing note for releases: ffmpeg GPL build and models are **not** redistributed in the release zip; users run `setup.ps1`. LibVLC (LGPL, dynamically loaded), OpenCV (Apache‑2.0), whisper.cpp (MIT) ship via NuGet runtime packages. Add `THIRD-PARTY-NOTICES.md`.

### 2.3 Native components & build

- **MVP: no custom native build.** All native code comes from NuGet runtime packages and lands in `bin/.../runtimes/win-x64/native/` (Whisper, OpenCV) and `bin/.../libvlc/win-x64/` (VLC).
- `native/whisper.cpp/` (optional, Milestone 9): `build-whisper.ps1` clones `ggml-org/whisper.cpp` at a pinned tag into `native/whisper.cpp/src` (gitignored), runs
  `cmake -B build -G "Visual Studio 17 2022" -A x64 -DBUILD_SHARED_LIBS=ON -DGGML_NATIVE=ON [-DGGML_CUDA=ON]` and `cmake --build build --config Release`, then copies `whisper.dll`, `ggml*.dll` to `native/bin/win-x64/`. The app loads them instead of the NuGet runtime when `Whisper:NativeLibraryPath` is set (Whisper.net `RuntimeOptions.LibraryPath`).
- Platform: **x64 only**. All projects: `<PlatformTarget>x64</PlatformTarget>`, `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` on executables.

---
