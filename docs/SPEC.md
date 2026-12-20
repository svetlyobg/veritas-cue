# veritas-cue — Technical Specification (index)

**veritas-cue is a behavioral and linguistic cue analyzer, not a lie detector.** Every output the app shows MUST be phrased as "indicator / cue / inconsistency", never "lie / deception / guilty".

The specification is split by section so agents read only what a task needs. Follow it literally; where it says MUST, do not substitute; spike results go to [`DECISIONS.md`](DECISIONS.md).

| File | Sections | Read when |
|------|----------|-----------|
| [`spec/00-overview.md`](spec/00-overview.md) | §0 decisions, §8 non-goals, §9 resolved/open | Always (short) |
| [`spec/01-architecture.md`](spec/01-architecture.md) | §1 layers, pipeline stages, job dir & per-stage hashes, threading | Touching the pipeline or resume logic |
| [`spec/02-stack.md`](spec/02-stack.md) | §2 NuGet versions, external binaries, `setup.ps1`, native | Adding packages, tools or models |
| [`spec/03-structure.md`](spec/03-structure.md) | §3 repo tree, project graph, classes per project, UI layout, player | Creating/moving classes, UI work |
| [`spec/04-models.md`](spec/04-models.md) | §4 DTO records, JSON rules, LLM schemas, Markdown report | Models, serialization, reporting |
| [`spec/05-llm.md`](spec/05-llm.md) | §5 system prompt, pass B/C prompts, validation, models | LLM work (M6) |
| [`spec/06-edge-cases.md`](spec/06-edge-cases.md) | §6 errors, media, yt-dlp, UTF-8, language, acoustics, speakers, LLM, vision, cancellation | Any service implementation |
| [`spec/07-milestones.md`](spec/07-milestones.md) | §7 open milestones (M5 →) | Starting a milestone |
| [`spec/done.md`](spec/done.md) | Completed M0–M4, M3.5 | Only for history |

Typical reading set per milestone: M7.1/M7.5 → 00, 03 (§3.4–3.5), 04, 07 · M5 → 00, 04, 07 · M6 → 00, 05, 04 (§4.5), 06 (§6.7), 07 · M7 → 00, 03 (§3.4–3.5), 07 · M8 → 00, 03, 06 (§6.8), 07.
