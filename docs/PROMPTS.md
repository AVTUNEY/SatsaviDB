# SatsaviDB — prompts to drive the work

Run the agent from the repository root so `CLAUDE.md` (or `AGENTS.md`) is loaded. One prompt per session or
worker. Fill in the `<PLACEHOLDERS>`. Item IDs (W1.1 …) refer to `docs/PLAN.md`.

---

## P1 — Fix a bug (correctness first)

```
Read CLAUDE.md, docs/PLAN.md and the module docs for <AREA> (docs/modules/<area>).
Bug: <SYMPTOM, failing test or repro, PLAN item ID>.

1. Reproduce it. Write the smallest deterministic regression test that fails for the right reason, in the
   test folder that owns the behavior (docs/testing.md). Show the failing output.
2. Find the root cause. Explain the mechanism with file paths and symbol names before changing code.
   If the fix would touch file format, WAL, locking, visibility, sync or public API: stop and report.
3. Make the smallest fix. Run the focused tests, then the full suite. For storage/transaction code also run
   tools/durability-gate.ps1.
4. Update the module doc (invariants / process-wide state / known issues) and the PLAN item status.
5. Run scripts/check-comments.sh --all and scripts/check-doc-sizes.sh.
Report: root cause, the test, the fix, actual test summary lines. Do not commit unless asked.
```

## P2 — SQL feature or semantic alignment with SQLite

```
Read CLAUDE.md, docs/CODING.md §5, docs/modules/compiler/README.md and docs/modules/planning/README.md.
Task: <FEATURE or SEMANTIC GAP, e.g. "make X match SQLite for NULL/affinity">.

1. Write differential tests first (SqliteSemanticDifferentialTests / SqliteDifferentialTests) covering NULLs,
   affinity, collation, empty input, overflow and ordering. Show which fail today.
2. Implement through the general path first. If a fast path exists for the same shape, make it identical and
   add a test that runs both paths on the same data.
3. Full suite + tools/hardening-campaign.ps1 with a short iteration count; report the seed.
4. Update docs/modules/compiler|planning|execution and docs/sqlite-compatibility.md.
```

## P3 — Performance work package

```
Read CLAUDE.md "Performance changes", docs/perf/scale-optimization/ and docs/modules/<area>.
Target: <METRIC and SCENARIO, e.g. "indexed insert reads/row at 1M">.

Follow the program gates exactly: record baseline command/commit/machine; identify or add a correctness
regression test; add a focused benchmark that validates its result; capture evidence (allocations, CPU, I/O,
contention) pointing at the cost center; define owner/lifetime before any pool; make the smallest change;
run focused tests, full suite, tools/production-benchmark-gate.ps1, smoke and 1M scale profiles.
Revert if the intended metric does not improve meaningfully. Record before/after in docs/perf/.
Never change durability mode, sync frequency, locking or format.
```

## P4 — Migrate comments out of an area (PLAN W2.2)

```
Read CLAUDE.md "No comments in code" and docs/modules/<area>.
Scope: <FOLDER, e.g. src/SatsaviDB/Storage/Wal>. List every comment with scripts/check-comments.sh --all | grep <folder>.

1. For each comment that carries information (reasoning, invariant, ordering, ownership, SQLite reference),
   add it to the right doc: docs/modules/<area> (invariants/state), docs/adr/ (design), or
   docs/sqlite-compatibility.md. Rename or extract methods where a name can carry the meaning instead.
2. Delete the comments, including /// XML docs. Behavior must not change: no code edits beyond renames/extractions.
3. Build, full suite, scripts/check-doc-sizes.sh. Show the before/after comment count for the folder.
```

## P5 — Document or refresh a module

```
Read CLAUDE.md and docs/modules/README.md. Area: <FOLDER>.
Rewrite docs/modules/<area> from the code as it is now, using the module template in docs/modules/README.md:
purpose, invariants (verified, with path + symbol), key types, flow, process-wide state, tests, recipes,
known issues with evidence. Every file ≤ 300 lines; no line numbers; mark inferences "Unverified:".
Report anything that looks like a bug instead of fixing it.
```

## P6 — Review a branch before PR

```
Read CLAUDE.md and docs/CODING.md. Review the diff of <BRANCH> against main for: correctness-priority
violations, cross-connection state, fast-path divergence, missing differential/regression tests, durability
ordering, public API changes without approval, comments added, docs not updated. Report findings with
path + symbol + concrete failure scenario. Do not edit files.
```

## P7 — Release candidate

```
Read CLAUDE.md, docs/PLAN.md W3 and docs/qualification/. Run tools/release-candidate-gate.ps1 with
<OPTIONS>. Report each gate's result with artifact paths. Do not tag or publish. List every PLAN W3 item that
is still open and draft release notes with the required power-loss wording from docs/production-hardening.md.
```
