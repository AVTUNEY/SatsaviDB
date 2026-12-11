# SatsaviDB — agent rules

SatsaviDB is a pure-C# embedded transactional SQL database (.NET 10), modeled on SQLite:
tokenizer → parser → binder → logical/physical planner → VDBE bytecode → B-tree → pager → WAL/journal → VFS.
Read `docs/PLAN.md` (status and next work) before starting any task, then the module doc for the area you touch.

## Where things are
- Doc map: `docs/README.md`. Module docs: `docs/modules/<area>` (purpose, invariants, process-wide state, tests, recipes).
- Conventions and reasoning: `docs/CODING.md`. Design decisions: `docs/adr/`. Ready-made task prompts: `docs/PROMPTS.md`.
- Public API contract: `docs/public-api.md`, pinned by `docs/public-api-manifest.txt` and `PublicApiSurfaceTests`.
- Test and qualification guides: `docs/testing.md`, `docs/qualification/`. Perf history: `docs/perf/`.

## Correctness priority (strict order)
1. Data integrity 2. Durability 3. Crash recovery 4. Transaction correctness 5. Concurrency correctness
6. Query correctness 7. Performance 8. Code style. A lower item never justifies weakening a higher one.

## Needs explicit human approval and an ADR first
- Any change to the database page format, WAL format, index format, checksums or file header.
- Any change to transaction, locking, visibility, sync or durability semantics; lock-free storage structures.
- Any public API change (new, removed or changed member). Update the manifest only after approval:
  `dotnet run -c Release --project tests/SatsaviDB.PublicApiContract -- --write-manifest docs/public-api-manifest.txt`
- Global mutable caches holding transaction- or database-specific state. New NuGet dependencies.
- Rewriting or regenerating anything under `tests/SatsaviDB.Tests/Fixtures/` (fixtures are immutable; see `docs/file-format-policy.md`).

## No comments in code (strict)
- No comments of any kind in `.cs` files: no `//`, `/* */`, `///` XML docs, `#region`, commented-out code, TODO/FIXME.
- Code explains itself through names, small methods and types. Reasoning goes to docs instead:
  design → `docs/adr/`; invariants, ordering rules, state ownership → `docs/modules/<area>`; SQLite differences → `docs/sqlite-compatibility.md`.
- Existing comments are being migrated (see `docs/PLAN.md`). When you touch a file, move its comments' content to
  the module doc, then delete them. Never delete a durability/ordering comment without recording it in docs first.
- Before reporting done: `scripts/check-comments.sh` (checks lines you added against `main`) must pass.

## Docs
- Every `.md` under `docs/` ≤ 300 lines; this file ≤ 100. Split into a folder with a `README.md` index when it grows.
- When behavior, invariants, process-wide state or a recipe changes, update the module doc in the same change.
- State only what the code does. Reference code as `path` + symbol name, never line numbers.
- `scripts/check-doc-sizes.sh` must pass.

## Engine rules
- Every SQL-visible behavior that SQLite defines must match SQLite. Prove it with a differential test
  (`tests/SatsaviDB.Tests/Sql/SqliteSemanticDifferentialTests.cs` or `SqliteDifferentialTests.cs`).
  Intentional differences need an entry in `docs/sqlite-compatibility.md` and human approval.
- No process-wide state that can carry rows, pages, cursors or schema between connections or databases.
  Pools must reset every field on return; document owner, lifetime and reset in the module doc.
- Specialised fast paths must be semantically identical to the general path (NULLs, collation, affinity,
  DISTINCT, LIMIT/OFFSET, ordering). Add an equivalence test that runs both.
- Hot paths (VDBE loop, record codec, cursors, B-tree, pager): no LINQ, no capturing lambdas, no boxing,
  no per-row allocations, no exceptions for control flow. Cold paths (DDL, PRAGMA, open, CLI, Desktop): plain readable C#.
- Follow `.editorconfig` (explicit types; `var` only when the type is apparent; braces; file-scoped namespaces).
- Implementation is `internal`; public surface lives in `src/SatsaviDB/Api` and namespace `SatsaviDB.IO`.

## Performance changes
Follow the work-package gates in `docs/perf/scale-optimization/`: baseline first, focused benchmark that validates
its result, smallest change, full suite + `tools/production-benchmark-gate.ps1`, record before/after, revert when
the gain is not meaningful. Never trade a durability or correctness guarantee for speed.

## Definition of done
1. Behavior understood from code and the module doc; regression test written first for bugs (must fail before the fix).
2. `dotnet build SatsaviDB.slnx -c Release` with 0 errors; the full test suite passes with nothing skipped.
   Paste the actual summary line when reporting.
3. Storage/WAL/transaction changes: `tools/durability-gate.ps1` passes. SQL semantic changes: differential tests pass.
4. Module docs, `docs/PLAN.md` status and (if needed) an ADR are updated.
5. `scripts/check-comments.sh` and `scripts/check-doc-sizes.sh` pass.

Never weaken, skip or delete an assertion, gate or fixture to make something pass.

## Git and GitHub (strict)
- Commits, branches, PR titles/bodies and review comments read as written by a human engineer. Never mention
  Claude, AI, assistants or agents. No `Co-Authored-By` or "Generated with" lines.
- Small, focused commits; one concern per branch (`fix/memory-db-isolation`, `docs/agent-guides`).
- Commit only when asked.

## Commands
- Restore/build: `dotnet restore SatsaviDB.slnx` then `dotnet build SatsaviDB.slnx -c Release --no-restore`
- Full tests (~1 min): `dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release --no-build`
- Focused: add `--filter "FullyQualifiedName~ClassName"`
- Gates (PowerShell, `pwsh`): `tools/durability-gate.ps1`, `tools/hardening-campaign.ps1`,
  `tools/production-benchmark-gate.ps1`, `tools/release-candidate-gate.ps1` (details: `docs/qualification/`)
- Checks: `scripts/check-comments.sh`, `scripts/check-doc-sizes.sh`
