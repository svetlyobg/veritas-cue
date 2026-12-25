# veritas-cue spec — Build plan — open milestones (§7)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 7. Step-by-step build plan for Antigravity

Each milestone ends with: `dotnet build -c Release` with zero warnings, `dotnet test --filter Category!=Integration` green, a commit `feat(mX): <summary>`, and an update to `docs/DECISIONS.md` if a spike was run. Do not start a milestone before the previous one passes.

Completed milestones (M0–M7.5, M3.5, M7.1) are in [`done.md`](done.md).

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
