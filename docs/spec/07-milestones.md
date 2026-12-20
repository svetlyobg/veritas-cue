# veritas-cue spec — Build plan — open milestones (§7)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 7. Step-by-step build plan for Antigravity

Each milestone ends with: `dotnet build -c Release` with zero warnings, `dotnet test --filter Category!=Integration` green, a commit `feat(mX): <summary>`, and an update to `docs/DECISIONS.md` if a spike was run. Do not start a milestone before the previous one passes.

Completed milestones (M0–M4, M3.5) are in [`done.md`](done.md).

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
2. Optional GPU runtimes (`-p:WhisperGpu=Cuda|Vulkan`), `native/whisper.cpp/build-whisper.ps1`.
3. Diarization quality: optional face↔speaker linking (active-speaker via mouth-landmark motion) so vision cues follow the subject when several faces are on screen.
4. Performance pass: whisper threads = physical cores; vision sampling adaptive.

### M10 — Packaging & GitHub Release
1. `dotnet publish src/VeritasCue.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -o publish/app` (single-file is NOT used: native DLLs and VLC plugins must stay as files).
2. Same for Cli into `publish/app` (shared folder).
3. Copy `setup.ps1`, `tools/manifest.json`, `prompts/`, empty `models/`, `tools/`, `README.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md` into the package.
4. Zip → `veritas-cue-<version>-win-x64.zip`; `release.yml` on tag `v*` attaches the zip and SHA‑256 to the GitHub Release.
5. First-run check in the app: missing tools/models → dialog with "Run setup.ps1" button (starts `pwsh -ExecutionPolicy Bypass -File setup.ps1` in a visible console).
6. Version from tag via `-p:Version=${{ github.ref_name }}` (strip `v`).
