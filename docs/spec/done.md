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

### M5 — Fusion & reporting
1. `CueFusionService` (merge cues overlapping > 50 % of same category; link cross-category cues within ±1 s via `RelatedCueIds`; severity from |z|: 2.5–3.5 Low, 3.5–5 Medium, > 5 High for acoustic/vision; from LLM field otherwise).
2. `JsonReportExporter`, `MarkdownReportExporter`, `ReportFileNamer`.
3. Golden-file tests for Markdown output (bg + en fixtures).
**Done when:** `vcue analyze sample.mp4 --no-llm --format json,md` produces both reports.

### M6 — Linguistic analysis (LLM)
1. `ILlmClient` ×3, `PromptLibrary`, `TranscriptWindowBuilder`, `LexiconPrefilter`, `LlmResponseValidator`, `LinguisticAnalyzer`.
2. Tests with a fake `HttpMessageHandler`: valid JSON, invalid JSON retry, hallucinated quote dropped, banned word dropped, unknown segment id dropped.
3. Evaluation set: `tests/fixtures/eval/` (committed `*.transcript.json` + expected cues `*.expected.json`). **Only synthetic or public-domain text may be committed — never transcripts of the maintainer's real recordings (meetings are private).** Real-recording evals live in gitignored `samples/eval/` and are run locally only. 10 bg + 10 en windows including **negative** examples (pro-drop, double negation, renarrative about others). `vcue eval` command prints precision/recall per category. Choose default Ollama model by best precision with recall ≥ 0.4; record in DECISIONS.md.

### M7 — WPF UI
1. Host/DI in `App.xaml.cs`; WPF-UI dark theme; `ShellWindow` layout (3.4); `DisclaimerBanner`.
2. `PlayerViewModel` + `VideoView` (3.5); `TranscriptViewModel` with click-to-seek and current-row highlight.
3. `TimelineControl` (lanes, colors, zoom, playhead, click-to-seek, tooltip).
4. Progress/cancel bar bound to `PipelineProgress`; error banner with details.
5. Speakers panel: list speakers (id, editable label, speech %, color), subject picker (changing it re-runs 4–7 only), speaker color stripe in the transcript and a thin speaker lane on the timeline; cues of non-subject speakers are never shown.
6. Settings page (diarization on/off, number of speakers or auto, threshold; whisper model picker from `models/whisper/*.bin`, default `ggml-large-v3-turbo-q5_0.bin`, language mode, vision toggle, LLM provider/endpoint/model, "Test connection", thresholds, baseline seconds).
7. Export menu (JSON/MD via `SaveFileDialog`, default folder `exports/`).
8. Open previous job (`File → Open report…` loads `report.json`).
**Done when:** full flow works on bg and en samples; seeking from transcript and timeline lands within 0.5 s.

### M7.1 — Fixes from the maintainer's manual UI test
1. Replay after end of media and re-run after cancel (LibVLC `Ended` state; never call LibVLC from its own event thread).
2. Speaker labels propagate everywhere (transcript, timeline, cue details, exports) and persist to `report.json` / `speakers.json` without re-running stages.
3. "Merge into…" for speakers (re-runs stages 4–7 only, persisted in the job manifest).
4. Transcript filter by speaker (multi-select), combined with the cue-category filter; "Export filtered transcript (MD)".
5. Settings hint for "Number of speakers" when auto-detection over-splits.
6. **Dissolve speaker** (Speakers panel): for a spurious speaker (e.g. S3 that is partly S1, partly S2) reassign each of its turns to the nearest remaining speaker by cosine similarity of speaker embeddings. Use sherpa-onnx `SpeakerEmbeddingExtractor` with the same embedding model as diarization; centroid per remaining speaker = mean embedding of its turns ≥ 1.5 s. Turns < 1.0 s or with best similarity < 0.5 (or margin to second-best < 0.05) stay unassigned and are listed for manual review. Re-runs stages 4–7 only.
7. **Manual assign**: select one or more segments in the transcript or turns on the speaker tracks → context menu "Assign to → S1/S2/…" (also "New speaker"). If a Whisper segment spans two speakers, offer "Split at word…" first.
8. All speaker edits (label, merge, dissolve, assign, split) are stored as an ordered edit log `speaker-edits.json` in the job dir and re-applied on top of `speakers.json` on resume; `transcript.attributed.json` is regenerated from it. Undo (Ctrl+Z) for the last edit. Unit tests for each edit type and for re-application order.
9. **Overlap visibility**: overlapping speech drawn hatched on the speaker tracks; overlap segments marked in the transcript (icon + tooltip "overlapping speech — acoustic cues disabled, words of the quieter speaker may be missing").
10. **LLM overlap marker**: lines whose segment has `Overlap = true` are sent as `[segmentId] [start-end] [S2] [lang] [overlap] text`; add to the §5.1 INPUT FORMAT: "Lines marked [overlap] contain simultaneous speech; text may be incomplete. Never report evasive or deflection on them." Re-run the M6 eval to confirm no regression.
11. **Interruption counter** (informational, not a cue): per speaker pair, count turns that start while the other speaker is still talking (overlap ≥ 0.3 s at the start). Shown in the Speakers panel and in the Markdown report's speakers table.

### M7.5 — Review UI (NLE-style timeline & inspector)
Goal: make a recording reviewable like in a video editor. All visuals show **measurements and cues only — never a score, index, percentage verdict or "calm/deceptive" state** (§8).
1. **Multi-track timeline** (replaces the flat lanes; keep virtualization and click-to-seek):
   - one track per speaker with word blocks (word timestamps), labelled with the speaker label; subject track highlighted;
   - waveform track (min/max per pixel column, precomputed once per job into `waveform.bin`, 200 peaks/s);
   - spectrogram track with the F0 contour overlaid (precompute `spectrogram.png` tiles per job: 16 kHz, 512-pt FFT, 160 hop, log-magnitude, 0–4 kHz; F0 from acoustics);
   - cue tracks as before, but each cue drawn as a **chip with a short text** (e.g. `PAUSE 1.9 s`, `"NO" AFTER 6.0 s`, `HEDGING`, `FILLER ×3`), collapsing to a colour bar when too narrow.
   - Zoom 5 s … full length; ruler with mm:ss.f; playhead synced.
2. **Response-latency readout**: large "Wait before answer X.X s" value with a 0–8 s bar, updated at the playhead from the nearest preceding `ResponseLatency` measurement (also shows values below the cue threshold, greyed).
3. **Inspector panel** (right side) for the selected speaker (default subject): live sparklines around the playhead (±10 s) for pitch (Hz), level (dB), speech rate, plus counters for fillers and pauses in the current turn; baseline shown as a dashed line.
4. **Captions over the video**: current segment text with speaker label, current word highlighted; toggle on/off. Must live in `VideoView.Content` (airspace, §3.5).
5. **Playback speed** 0.5× / 0.75× / 1× (`MediaPlayer.SetRate`).
6. **Filler cue** (`CueCategory.Filler`, Linguistic lane, `CueSource.Lexicon`):
   - Spike first: Whisper tends to drop disfluencies. Test on `samples/` whether an initial prompt that contains fillers (bg: "Ами, ъъъ, такова, значи…"; en: "Um, uh, like, you know…") keeps them, and measure the false-insertion rate. Record in DECISIONS.md.
   - Fallback if the prompt is unreliable: count short voiced segments (150–600 ms, VAD speech, F0 flat ±10 %) with no word inside them as `filler?` (confidence 0.4).
   - Cue rule: filler rate per subject turn vs the subject's baseline filler rate (robust z ≥ 2.5) or ≥ 3 fillers in a ≤ 10 s answer.
   - Lexicon: bg `ъъъ, ммм, ами, такова, значи, абе, един вид, нали`; en `um, uh, er, like, you know, I mean`. `нали`/`like`/`значи` count only when they are not syntactically required (sentence-initial or isolated) — keep conservative.
7. **Optional SRT import** (`File → Import subtitles…` and `vcue analyze --srt <file>`): use an existing `.srt` as the transcript and skip Whisper; mark `Transcript.ModelName = "srt-import"`, words get proportional timestamps, quality flag `LowAsrConfidence` if no punctuation. Whisper stays the default.
**Done when:** on `bg-multiple.mp4` the reviewer can follow who speaks, see waveform/spectrogram, read latency and filler chips, and seek from any track; UI stays ≥ 30 fps while playing on a 1-hour job.

### M8 — Vision module (optional toggle)
1. Vision classes (3.3), models from `models/vision/`.
2. Tests on a short recorded clip (integration).
3. Face lane appears in the timeline only when enabled and `FaceCoverage ≥ 0.5`.
4. **Face cam view**: a zoomed crop of the subject's face next to the program video (crop from the tracked face box, smoothed over 0.5 s), with EAR/blink, gaze and head-pose overlays drawn as simple markers. Rendered from OpenCV frames in a separate WPF `Image` (not inside VLC). Signal tracks for blink / gaze / head motion added to the M7.5 timeline.

### M9 — Hardening & optional extras
1. Manual `SubjectRanges` UI (drag on timeline) as override/fallback for diarization.
2. Optional GPU runtimes (`-p:WhisperGpu=Cuda12|Vulkan`), `native/whisper.cpp/build-whisper.ps1`.
3. Diarization quality: optional face↔speaker linking (active-speaker via mouth-landmark motion) so vision cues follow the subject when several faces are on screen.
4. Performance pass: whisper threads = physical cores; vision sampling adaptive.

### M10 — Packaging & GitHub Release
1. `dotnet publish src/VeritasCue.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -o publish/app` (single-file is NOT used: native DLLs and VLC plugins must stay as files).
2. Same for Cli into `publish/app` (shared folder).
3. Copy `setup.ps1`, `tools/manifest.json`, `prompts/`, empty `models/`, `tools/`, `README.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md` into the package.
4. Zip → `veritas-cue-<version>-win-x64.zip`; `release.yml` on tag `v*` attaches the zip and SHA‑256 to the GitHub Release.
5. First-run check in the app: missing tools/models → dialog with "Run setup.ps1" button (starts `pwsh -ExecutionPolicy Bypass -File setup.ps1` in a visible console).
6. Version from tag via `-p:Version=${{ github.ref_name }}` (strip `v`).
