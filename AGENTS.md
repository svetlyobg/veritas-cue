# AGENTS.md — rules for AI coding agents

veritas-cue: local-first Windows app (.NET 10, WPF) for behavioral and linguistic **cue** analysis of bg/en video. It is **not a lie detector**: never use "lie / deception / guilty" in UI, reports or prompts.

## Read only what you need
- Spec index: `docs/SPEC.md` (table of which `docs/spec/*.md` file covers what). Always read `docs/spec/00-overview.md`; then only the sections your task needs.
- Next work: `docs/spec/07-milestones.md`. Completed milestones: `docs/spec/done.md` (history, do not re-implement).
- Spike results and deviations: `docs/DECISIONS.md` — append, never rewrite history.

## Hard rules
- No Python. No new NuGet package outside `Directory.Packages.props` (central, pinned versions).
- `TreatWarningsAsErrors` is on. Before every commit: `dotnet format`, `dotnet build -c Release` (0 warnings), `dotnet test -c Release --filter "Category!=Integration"`.
- Integration tests need `./setup.ps1` tools/models and are tagged `[Trait("Category","Integration")]`.
- UTF-8 without BOM everywhere; Cyrillic stays literal in JSON.
- **Privacy:** `samples/` and `exports/` can hold private meeting recordings and transcripts. Never commit them, never copy their text into tests, fixtures, docs or commit messages. Test fixtures use synthetic or public-domain text only.
- Commit messages: Conventional Commits (`feat(mX):`, `fix(area):`, `test(mX):`, `docs:`, `chore:`). Do not push unless the maintainer asks.
