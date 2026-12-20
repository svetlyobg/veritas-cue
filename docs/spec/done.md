# veritas-cue spec — Completed milestones (history, do not re-implement)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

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
