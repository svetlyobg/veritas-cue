# veritas-cue spec — Build plan — open milestones (§7)

> Part of the split specification. Index: [`docs/SPEC.md`](../SPEC.md). Section numbers (§x.y) are stable across files.

## 7. Step-by-step build plan for Antigravity

Each milestone ends with: `dotnet build -c Release` with zero warnings, `dotnet test --filter Category!=Integration` green, a commit `feat(mX): <summary>`, and an update to `docs/DECISIONS.md` if a spike was run. Do not start a milestone before the previous one passes.

Completed milestones (M0–M8, M3.5, M7.1, M7.5, M10) are in [`done.md`](done.md).

### M9 — Hardening & optional extras
1. Manual `SubjectRanges` UI (drag on timeline) as override/fallback for diarization.
2. Optional GPU runtimes (`-p:WhisperGpu=Cuda|Vulkan`), `native/whisper.cpp/build-whisper.ps1`.
3. Diarization quality: optional face↔speaker linking (active-speaker via mouth-landmark motion) so vision cues follow the subject when several faces are on screen.
4. Performance pass: whisper threads = physical cores; vision sampling adaptive.
