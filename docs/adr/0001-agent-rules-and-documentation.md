# ADR-0001. Agent rules, no code comments, documentation layout

Status: accepted
Date: 2026-12-12

## Context
Work on SatsaviDB is increasingly done by coding agents. The codebase is about 93k lines of engine code with
few navigation aids: two referenced docs were never committed, an immutable fixture was lost in a restructure,
and CI was disabled without anyone noticing. Agents need short, enforced rules and docs that let them find the
owner of a behavior quickly. The WoodRun project uses the same approach successfully.

## Decision
- `CLAUDE.md` (≤ 100 lines) holds the agent rules; `AGENTS.md` points to it for other agents.
- `docs/` is the navigation layer: `PLAN.md` (status), `CODING.md` (conventions), `modules/<area>`
  (purpose, invariants, process-wide state, tests, recipes, known issues), `adr/`, `PROMPTS.md`,
  `testing.md`, `qualification/`, `perf/`, `sqlite-compatibility.md`.
- Every `.md` under `docs/` is at most 300 lines; larger topics become folders with a `README.md` index.
  Source files have no size limit.
- Source files contain no comments of any kind, including `///` XML documentation. Reasoning moves to docs.
  Existing comments (2,289 lines at adoption) are migrated area by area (PLAN W2.2); after that,
  `GenerateDocumentationFile` is turned off in `Directory.Build.props`.
- Commits and PRs read as written by an engineer, with no AI attribution.

## Consequences
- The NuGet package will ship without XML IntelliSense docs; `docs/public-api.md` is the API reference.
- `scripts/check-comments.sh` enforces "no new comments" against `main` immediately; `--all` becomes the gate
  once migration finishes. `scripts/check-doc-sizes.sh` enforces doc sizes.
- Module docs must be updated with behavior changes, or they rot; the definition of done requires it.
