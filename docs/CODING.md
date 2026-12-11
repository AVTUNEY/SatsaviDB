# SatsaviDB — coding guide

`CLAUDE.md` has the short rules. This file has the reasoning, the layering and the conventions that apply
across modules. Module-specific rules live in `docs/modules/<area>`.

## 1. Layers and dependency direction

```
Api (SatsaviDB, SatsaviDB.IO, SatsaviDB.Types)        public surface; composes everything
  └─ Compiler  (parse → bind → logical → physical plan → VDBE program)
       └─ Execution  (VDBE interpreter, cursors, records, sort, agg, joins, windows)
            ├─ Functions  (scalar/aggregate/JSON/date built-ins)
            └─ Storage  (B-tree → pager/cache → WAL/journal → VFS; writer coordination)
Infrastructure  (pools, caches, codecs, SIMD, statistics, threading) — leaf utilities
```

Intended rule: dependencies point down. Storage knows nothing about SQL; Infrastructure knows nothing about
the layers above it. Existing exceptions (do not add new ones; remove when touching the file):

| From → to | Files |
|---|---|
| Execution → Compiler | `Execution/Core/VdbeExecutor.cs`, `Execution/Core/VdbeTypes.cs`, `Execution/Aggregation/VdbeExecutor.Aggregation.cs`, `Execution/Operations/VdbeExecutor.DmlOps.cs`, `Execution/VirtualTables/VdbeExecutor.VirtualTableOps.cs`, `Execution/Cursors/VdbeExecutor.{IndexConstraintOps,IndexSeekOps,CursorUtilityOps}.cs` (schema types such as `TableInfo`/`IndexInfo`) |
| Storage → Compiler/Execution | `Storage/Indexes/PersistentIndexStore.cs` |
| Infrastructure → Compiler/Execution | `Infrastructure/Memory/{MemArrayPool,StatementPool,EphemeralRowFingerprintSetPool,EphemeralRowFingerprintIndexPool}.cs`, `Infrastructure/Common/SorterComparer.cs`, `Infrastructure/Caching/{AggSlotArrayPool,QueryPlanCache,StatementCache,MemValuePool}.cs` |

These pools and caches are engine-specific, not generic utilities. Moving them next to their owner is preferred
over adding more cross-layer references.

## 2. Two kinds of code

| | Hot path | Cold path |
|---|---|---|
| Where | VDBE dispatch loop, opcode handlers, record codec, cursors, B-tree seek/step, page cache hit, WAL frame lookup, comparison, sort/agg inner loops | Open, schema load, DDL, PRAGMA, ANALYZE, backup/restore, CLI, Desktop, diagnostics |
| Priority | Zero steady-state allocation, predictable branches, measured | Readability and obvious correctness |
| Allowed | Spans, `stackalloc`, pooled buffers with a documented owner, structs, SIMD | LINQ, records, plain collections, exceptions for errors |

Do not bring hot-path tricks into cold code. Do as much work as possible at compile/prepare time so execution
is a tight loop over precomputed state.

## 3. State ownership and pooling

Most bugs in this engine class come from state outliving its owner. Rules:

- Every pool, cache and reusable buffer has a single documented owner (connection, statement, cursor, or
  process), a lifetime, a key, and a reset contract. Record them in the module doc's "Process-wide state".
- Process-wide (static or `[ThreadStatic]`) state must never hold rows, pages, cursors, schema or anything
  derived from a specific database or transaction. Caches of that kind belong to a connection or database
  environment and are keyed by database identity, not by SQL text or file name.
- `:memory:` databases have no unique path. Any key built from a data-source name is wrong for them.
- An object returned to a pool must have every field reset or reassigned on rent. Add a test that renting
  after a different connection used the object cannot observe the previous owner's data.
- A pooled buffer is returned in `finally`. Borrowed spans never escape the call that borrowed them.

## 4. Errors

- Engine failures surface as `SatsaviException` with a `ResultCode` (and extended code where it exists).
  Do not throw raw .NET exceptions across the public API except standard argument exceptions, which the
  contract tests pin (`tests/SatsaviDB.Tests/Infrastructure/*ContractTests.cs`).
- Internal code paths that mirror SQLite return `ResultCode` rather than throwing. Exceptions are for
  bugs, corruption and I/O faults, not control flow.
- Cleanup failures during error handling must not hide the original error; follow the existing
  `ReportSuppressedCleanupFailure` pattern in the connection code.
- An operation that returned an error must never be reported as committed.

## 5. SQL semantics

- SQLite is the reference for every SQL-visible behavior: type affinity, NULL handling, collation,
  comparison, integer overflow, aggregate results, ordering guarantees, error conditions.
- New SQL behavior needs a differential test against SQLite (`Microsoft.Data.Sqlite` is a test dependency).
  Use `SqliteSemanticDifferentialTests` for value-level checks across many inputs.
- Intentional differences are listed in `docs/sqlite-compatibility.md` with the test that pins each one.

## 6. Public API

- The public surface is small and frozen by `PublicApiSurfaceTests` (fingerprint) and
  `docs/public-api-manifest.txt`. Everything else is `internal`.
- Tests and benchmarks see internals through `InternalsVisibleTo` (`src/SatsaviDB/Properties/AssemblyInfo.cs`).
- The library is trimming- and AOT-compatible (`IsAotCompatible`). No reflection-based features.

## 7. Style

- `.editorconfig` is the source of truth: explicit types (`var` only when the type is apparent), braces,
  file-scoped namespaces, `_camelCase` private fields, sealed classes unless designed for inheritance.
- Partial classes split large owners by concern (e.g. `VdbeExecutor.*.cs`, `PhysicalSelectCompiler.*.cs`).
  Name each part after its concern, keep it beside the state or opcode family it owns.
- No comments (see `CLAUDE.md`). Names carry intent; docs carry reasoning.

## 8. Tests

- Place tests by owning layer (`tests/SatsaviDB.Tests/README.md`). Durability and performance tests stay in
  their own folders so release gates are auditable.
- Tests use unique temp directories and dispose connections. Tests run in parallel; never rely on process-wide
  engine state being empty or unchanged.
- A bug fix starts with a test that fails for the right reason. Randomized tests report their replay seed.
- Never weaken an assertion, gate threshold or fixture to make a change pass.
