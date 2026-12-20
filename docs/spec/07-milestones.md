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

### M8 — Vision module (optional toggle)
1. Vision classes (3.3), models from `models/vision/`.
2. Tests on a short recorded clip (integration).
3. Face lane appears in the timeline only when enabled and `FaceCoverage ≥ 0.5`.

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
