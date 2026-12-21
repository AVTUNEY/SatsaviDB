# SatsaviDB — plan and status

Last reviewed: 2026-12-12 at commit `9b42b06`. Target release: `1.0.0-preview.1` (see `README.md`).
Update this file in the same change that moves an item. Status values: not started, in progress, blocked,
done, deferred (needs approval).

## Health snapshot

| Check | State |
|---|---|
| `dotnet build SatsaviDB.slnx -c Release` | 0 errors; test project warning-free after W2.4 |
| Full test suite | 5,810 / 5,810 on `test/wider-sqlite-comparison`; durability (173) gate passes; 0 code comments |
| CI (`production-gates`) | Disabled on GitHub (`disabled_manually`); last run 2026-07-18. PRs #10–#21 merged without CI |
| CI (`powerloss-qualification`) | Active, manual dispatch |
| License | MIT (`LICENSE`, `PackageLicenseExpression`) |
| Physical power-loss evidence | Not in repo; external blocker for that claim only |

## W0 — Data integrity (stop-ship; verified 2026-12-12)

| ID | Item | Status | Acceptance |
|---|---|---|---|
| W0.1 | Duplicate `CREATE TABLE`/`CREATE VIEW`/`CREATE INDEX` and cross-kind name collisions were accepted and wrote a second catalog row, making the database unopenable. Fixed: SQLite-equivalent name checks in `DdlCompiler`; commands now recompile after their own connection's DDL (`PlanGeneration`), so a re-executed CREATE cannot bypass the check | done (`fix/data-integrity`) | Second CREATE fails with SQLite's error; file reopens; regression + differential test |
| W0.7 | `TEMP`/`TEMPORARY` is parsed but ignored: temp tables are written to the main file catalog and persist; a temp table shadowing a main table made the file unopenable (now rejected with "table t already exists" by W0.1; SQLite allows it) | done (wave 3, ADR-0017/0021; temp virtual tables still rejected; temp writes take the main writer lock) | Temp schema implemented or TEMP rejected explicitly; reopen + differential tests |
| W0.8 | Failed DDL leaves schema changes behind: `CREATE TABLE s(a FOO) STRICT` throws after `AddTable`; later `SELECT * FROM s` returns `satsavi_master` rows (`docs/modules/compiler/statements.md`) | done (wave 1) | Failed DDL leaves schema and catalog unchanged; test |
| W0.2 | Schema objects lost on reopen: triggers never persisted (`TriggerCompiler.Compile` emits only `Halt`); ALTER TABLE updates only in-memory schema; views saved but `LoadSchema` reads only `table`/`index` rows; FTS tables memory-only (`docs/modules/compiler/schema.md`) | done (wave 1, ADR-0005) | Reopen tests for every DDL kind; `integrity_check` ok |
| W0.3 | Partial and expression indexes return wrong rows: index access paths ignore `WhereExpr` (`LogicalPhysicalPlanBuilder.TryBuildIndexAccessPath`, `TryBuildOrderingIndexScan`, `TryBuildGroupingOrderedAccessPath`); `CompileCreateIndex` stores column 0 for expression columns | done (wave 1) | Differential tests for partial/expression indexes under WHERE, ORDER BY, GROUP BY |
| W0.4 | Explicit NULL in a column with DEFAULT reads back as the default (`ExprCompiler.Compile`, `ExprKind.Column`) | done (wave 1) | Differential test |
| W0.5 | Rowid varint corruption: values ≥ 2^56 or negative are written in a layout `ReadVarInt64` misreads (`BTree.WriteVarInt`). Rowid -1 reads back as -129, 2^56 as 2^57, `long.MinValue` as 0. Verified with the CLI. Likely affects any 9-byte varint; check record codec too | done (wave 1, ADR-0002) | Round-trip tests over boundary values; existing-file impact assessed against format policy |
| W0.6 | `PRAGMA journal_mode=delete` does not leave WAL: `BTree.SetJournalMode` closes WAL without checkpoint, `-wal` never deleted, `Pager.OpenExistingWalIfPresent` re-enters WAL next transaction | done (wave 1, ADR-0003) | Mode switch checkpoints, removes `-wal`, stays in DELETE across reopen; durability gate green |

## W1b — SQL correctness (compiler review, reproduced; `docs/modules/compiler/`)

| ID | Item | Status |
|---|---|---|
| W1b.1 | Unknown column compiles to column 0 (`CompileContext.ResolveColumnFull` returns `(0,0,null)`); `SELECT nosuchcol FROM d` returns `a`. Verified with the CLI | done (wave 1) |
| W1b.2 | `JOIN … USING` and `NATURAL JOIN` return the cross product (`Binder.BindFrom` binds only `JoinOn`); untested | done (wave 1) |
| W1b.3 | `StatementSerializer` is lossy (`CAST(x AS )`, drops NOT in NOT LIKE/IN/BETWEEN, drops CTEs, drops SELECT of INSERT…SELECT); breaks views, subqueries, compound branches, trigger bodies | done (wave 1) |
| W1b.4 | FK actions do not parse: `ON DELETE CASCADE` → parse error (keywords matched as identifiers in `ParseInlineConstraint`/`ParseTableConstraint`); `PRAGMA foreign_keys` always reports 1 | done (wave 2, enforcement in ADR-0014) |
| W1b.5 | `CREATE TABLE … AS SELECT` ignores aggregates, DISTINCT, ORDER BY, LIMIT; FROM-subquery throws `NullReferenceException` and leaves the table in the schema | done (wave 1) |
| W1b.6 | Parser: trailing garbage accepted (`ParseOne` no EOF check); `VACUUM INTO` does a plain VACUUM; `x BETWEEN 1+1 AND 9` parse error; integers beyond `long` become 0; `END TRANSACTION` rejected | done (wave 1) |
| W1b.8 | Identifiers are case-folded to lower case everywhere (`SELECT 1 AS Qz` returns column `qz`; SQLite keeps `Qz`); error messages and result column names differ in case. `SchemaNameCollisionTests` compares messages case-insensitively via `IdentifierCaseFoldingGap` until fixed | done (wave 4, ADR-0029: spelling preserved; ASCII-only case folding; plan cache keyed by exact text) |
| W1b.7 | FTS `NOT` / `-` queries return no rows; simple `CASE NULL WHEN NULL` matches | done (wave 1) |

Acceptance for every W1b item: SQLite differential test first (fails before, passes after), entry removed from
`docs/sqlite-compatibility.md` known gaps.

## W1 — Correctness and broken gates (do first)

| ID | Item | Status | Acceptance |
|---|---|---|---|
| W1.1 | Cross-database state leak: a `:memory:` connection reads a `satsavi_master` row (`users`, rootpage 0) written by `SchemaCorruptionTests` into a different file database. Reproduces about 1 in 3 runs of `--filter "FullyQualifiedName~CommandParameterContractTests\|FullyQualifiedName~SchemaCorruptionTests"`; passes alone. Strongest lead (reproduced separately): `VdbeMem.SerialGet` sets `MemFlags.Null` without `Release`, so the Mem keeps its old `Z` buffer but loses the not-owned flag; the next text is copied into that buffer, which can be a shared entry of the thread-static `s_shortTextCache`. Repro: reader A on 'aa', connection B on the same thread scans 'aa', NULL, 'zz' → `readerA.GetString(0)` returns 'zz'. Same pattern in `Opcode.SoftNull`, `Vdbe.CloneTemplate`, `PrepareBlobWrite`, `ExecuteMakeRecord`. Not yet proven to be the `satsavi_master` failure — see `docs/modules/execution/statement-lifecycle-and-pooling.md` | done (wave 1): page buffers from `ArrayPool.Shared` were reused unzeroed and a `:memory:` database (which never reads pages) loaded another database's page 1; also fixed Mem buffer reuse (ADR-0009) | Root cause documented; deterministic regression test that fails before the fix; 20 consecutive full-suite runs green |
| W1.2 | Immutable fixture `basic.satsavi` was deleted by restructure commit `64eab07` (stale `.gitignore` negation). Restored byte-for-byte from `22e2c08` (SHA-256 `e80e5205…` matches manifest); negation fixed to `tests/SatsaviDB.Tests/Fixtures/**/*.satsavi` | done (`fix/data-integrity`) | `FileFormatCompatibilityTests` passes; `git check-ignore` no longer matches the fixture |
| W1.3 | `docs/public-api-manifest.txt` was never committed | done (docs change) | `PublicApiSurfaceTests` 4/4 |
| W1.4 | Re-enable `production-gates` and get every job green after the src/tests/tools restructure | done locally (wave 1); workflow still disabled on GitHub | All jobs green on `main`; nightly schedule running |
| W1.5 | Decide fate of `QueryResultCache`, `ResultSetCache` and public `GlobalConfig.EnableResultCache` (written/invalidated but never read for lookups). Never referenced at all: `HybridPageCache`, `UnmanagedPageCache`, `UnmanagedMemoryPool`, `MemoryJournal`, `StatementCache`, `MemValuePool`, `SatsaviParameterPool`, `TableAnalyzer`, `ComparerCache`, `ByteArrayPoolHelper`; global `QueryPlanCache` cleared but never filled (`docs/modules/infrastructure.md`). None is keyed by database. Also ~13 never-read `GlobalConfig` properties, write-only `StatisticsRegistry`, uncalled `ExternalSorter.GetOptimalHeapSize` (`docs/modules/api/README.md`) | done (wave 1, ADR-0010) | Removed or wired with per-database keys; public API change approved if needed |
| W1.6 | CI gate gaps: `production-benchmark-gate` runs with `-SkipTiming`; no job runs `release-candidate-gate.ps1`, `scale-qualification.ps1` or `validate-powerloss-evidence.ps1`; `ext4-device-loss` job does not upload evidence; PR runs cannot lower `-SemanticIterations` (10,000 per seed). See `docs/qualification/ci.md` | done (wave 1) | Gaps closed or accepted in an ADR |
| W1.7 | Named parameters bind by insertion order, not by name; each occurrence of a repeated `@x` gets its own slot, so the second use binds NULL (`SatsaviCommand.BindParameters`; probe-confirmed) | done (wave 1) | Differential test vs SQLite for named, repeated and out-of-order parameters |
| W1.8 | Disposed commands are handed out again by `SatsaviCommandPool.RentInternal` → `ResetForReuse`; a stale reference executes the new owner's SQL (probe-confirmed) | done (wave 1) | Using a disposed command throws `ObjectDisposedException` even after the pool reuses its storage |
| W1.9 | Operation lease can be released twice (`SatsaviDataReader.Advance` error path + `ExecuteReader` catch); disposing that command clears another open reader's lease (probe-confirmed) | done (wave 1) | Regression test: overlapping-operation rejection still holds after a failed re-execution |
| W1.10 | Writer detection uses the first keyword only (`SatsaviCommand.RequiresWriterOwnership`): `REPLACE INTO`, `WITH … INSERT`, leading comments skip the writer gate and cache invalidation. Unverified whether a lower layer still serializes these writes | done (wave 1) | Concurrency test with each statement form; writer gate decided from the compiled statement, not text |
| W1.11 | Functions: multi-argument `max()`/`min()` return NULL (aggregate registration overwrites scalar; `FunctionRegistry` keyed by name only); unknown functions return NULL instead of an error; arity never checked (`FuncDef.NArg` unread), `upper()` throws `IndexOutOfRangeException` (probe-confirmed) | done (wave 1) | SQLite differential tests for scalar/aggregate overloads, unknown function and wrong-arity errors |
| W1.12 | Error reporting: WAL backpressure timeout reported as "another process owns this database's writer role" (`AcquireWriterGate`); script and SQL-transaction paths drop error codes (`TryExecuteScriptNonQuery`, `TryExecuteTclDirectNonQuery`); `SatsaviCommand.Transaction` stored but unused; `SatsaviDiagnosticKind.Recovery` never emitted | done (wave 1) | Each path surfaces the correct `ResultCode` and message; tests pin them |

## W1d — Wrong query results from planner fast paths (`docs/modules/planning/`)

Verified against `sqlite3` on 2026-12-12: d.1, d.4, d.6. Others reproduced by the module review against the
Release DLL. A query wrapped in `count(*)` often takes a different, correct path, so tests must assert the
rows of the direct query.

| ID | Item | Status |
|---|---|---|
| W1d.1 | `GROUP BY` without aggregates normalized to DISTINCT on the select list (`QueryOptimizer.NormalizeGroupByWithoutAggregates`): `SELECT a FROM g GROUP BY a,b` loses rows | done |
| W1d.2 | Upper-bound-only index ranges include NULL keys (`EmitIndexRangePosition`, `FilteredAggregateEmitter.TryEmitIndexedCountStar`); count-star emitter also matches `n = NULL` | done |
| W1d.3 | ORDER BY dropped for IN-list and LIKE-prefix index scans (`LogicalPhysicalPlanBuilder.AddIndexProperties` marks them ordered; `BuildSort` removes the sort) | done |
| W1d.4 | IN-list index scans return duplicate rows for repeated values (`EmitIndexMultiPointProjection`, `FilteredAggregateEmitter.EmitIndexMultiPoint`) | done |
| W1d.5 | Partial indexes used for full ORDER BY / DISTINCT / streaming GROUP BY (`TryFindSingleTableOrderIndex`, `FindDistinctCoveringIndex`, `AnalyzePhysicalAggregateStreamingPlan`); see W0.3 | done |
| W1d.6 | Index seek and index ordering ignore column collation (`COLLATE NOCASE`: 2 rows by scan, 1 with index) | done (NOCASE/RTRIM indexes are maintained but never used for seeks) |
| W1d.7 | RIGHT JOIN rewrite swaps FROM items (`PhysicalJoinReorderRules.NormalizeRightJoins`): wrong column order and values; `a JOIN b RIGHT JOIN c` returns garbage | done (wave 3) |
| W1d.8 | Window functions (`TryCompilePhysicalWindowSelect`): only the first window spec is honored; `sum() OVER (PARTITION BY g)` is a running sum; `sum() OVER () … ORDER BY` returns wrong columns | done (wave 3) |
| W1d.9 | DISTINCT + OFFSET applies OFFSET before dedup (`EmitSelect`); `case_sensitive_like` LIKE-prefix rewrite loses rows (`OptimizeLikeExpr`); hash join treats `1` and `1.0` as different keys; `InlineSingleUseCtes` drops a CTE still referenced by a subquery; recursive-CTE counter fast paths ignore LIMIT and overflow | done (the shared tier-1 emitter still skipped duplicates until W5.95) |
| W1d.10 | Dead planner code: `QueryJoinPlanner`, `HashJoinBuilder`, `ExternalSorter`, `TryCompileSimpleNestedLoopJoin`, `ClauseOptimizer.IsSimpleCountStar`, `ClauseOptimizer.CanUseTopKHeap`; both compiler tiers emit the same `"physical-plan compiler"` marker so tests cannot tell which tier ran | done (tier 2 EXPLAIN marker: "general select compiler") |

Acceptance: a SQLite differential test per shape that asserts rows (not counts), plus a test that runs the fast
path and the general path on the same data (`CLAUDE.md` engine rules).

## W1e — Execution state reuse (`docs/modules/execution/`)

| ID | Item | Status |
|---|---|---|
| W1e.1 | Stale scalar subquery on re-execution: `ExecutionFrame.SubqueryCache` survives `ResetProgram`/`BeginExecution`; re-running `SELECT y, (SELECT max(x) FROM t) FROM u` after an insert returns the old value (reproduced) | done |
| W1e.2 | `BindText` after `BindBlob` on the same slot writes into the caller's `byte[]` (reproduced) | done |
| W1e.3 | Rowid payload cache survives `Reset` and is invalidated only by `DataChangeVersion`, which moves only for DML text run on the same connection; writes from other connections do not invalidate it (`ExecuteBtreeCursorOpen`) | done |
| W1e.4 | Cursor reuse in `ExecuteBtreeCursorOpen` matches root page + write flag without comparing the `BTree`; the attached-database branch replaces the cursor without closing it | done |
| W1e.5 | After Return, `SatsaviStatement` still references a `Vdbe` already back in `VdbeObjectPool`; `Reset`/`Column*` do not check `_disposed`; `FunctionContext` keeps the old connection and registers. Pooled commands have no ownership token (relates to W1.8) | done (statements; command ownership is W1.8) |
| W1e.6 | `CloneTemplate` resets only flags; `Mem.Release` skips Null/Int Mems, so buffer references cross executions (feeds W1.1) | done |
| W1e.7 | `TryCacheRecordHeader` ignores `RowHeaderUsesPayloadCache` and can overwrite a shared header (not reproduced); `GetUnmatchedOuterRow` validates but has no handler; `Step` resets `_aggCount` but not `_aggSlotIndex` (32+ aggregates); `BatchOperations`, `IndexSeekBuffer` unused | done |

Fix direction (needs a design note first): give every pooled object an ownership token and reset on rent,
make Mem ownership transitions go through one method that always releases, and key every cache by
connection + database identity + data version.

## W1c — Storage and concurrency risks (`docs/modules/storage/`; inferred, need a test first)

| ID | Item | Status |
|---|---|---|
| W1c.1 | `Wal.Checkpoint` copies frames into the database without syncing the WAL first; under NORMAL a power cut mid-checkpoint may tear the database | done (ADR-0004) |
| W1c.2 | Reader/checkpoint race: `BTree.BeginTrans` refreshes the WAL snapshot before `Pager.SharedLock` registers the reader slot; a RESTART/TRUNCATE checkpoint in between leaves the reader on a reset WAL | done (ADR-0004) |
| W1c.3 | Group-commit stall: leader calls `FreezeWriters(Timeout.Infinite)` after releasing the writer role; an explicit transaction holding the role delays its commit indefinitely | done (ADR-0004) |
| W1c.4 | `DatabaseEnvironment.Environments`, `WalIndexFile.ProcessLocks`/`Handles` compare paths case-insensitively; on Linux `a.db` and `A.db` share one writer queue | done (ADR-0004) |
| W1c.5 | Rollback mode writer starvation: `FileLockTable` never sets PENDING on RESERVED→EXCLUSIVE | done (ADR-0004) |
| W1c.6 | `WalIndexFile` creates real `-shm`, `.coord-lock`, `.writer-lock` files outside the VFS (also in DELETE mode), so `FaultFileRole.WalIndex` can never be injected | design only (ADR-0004 staged plan) |

Each item: write the failing test (crash-point, fault-injection or concurrency) before changing code. Any fix
touching sync, locking or visibility needs an ADR and approval (`CLAUDE.md`).

## W5 — Found during wave 1 (not yet started)

| ID | Item | Found by | Status |
|---|---|---|---|
| W5.1 | WAL mode: `BEGIN; INSERT; ROLLBACK` kept the rolled-back pages in the connection's cache and the next commit persisted them (also on `main`). Fixed: WAL rollback discards the page cache | schema review | done (`integration/plan-wave1`) |
| W5.2 | A failed UNIQUE insert still persists its row (not reproduced with a failing multi-row INSERT in WAL or DELETE mode; get the exact repro first) | schema review | done (wave 2, ADR-0018: a failed statement rolls back only itself) |
| W5.3 | PERSIST failed with "Corrupt" after any commit; TRUNCATE/PERSIST transactions after the first wrote no journal header at offset 0 (crash recovery impossible); a second connection could not open a persisted journal. Fixed | storage review | done (`integration/plan-wave1`) |
| W5.18 | `journal_mode=MEMORY` writes a disk journal but `RecoverFromJournalIfNeeded` skips recovery for it: a crash leaves the database torn | storage doc | done (wave 2, ADR-0013) |
| W5.19 | Journal replay (recovery and rollback) is not followed by a database fsync before the journal is deleted | storage doc | done (wave 2, ADR-0013); also fixed: a failed journal delete at commit kept the rows of a commit reported as failed |
| W5.4 | Rollback-journal mode: a second connection keeps a stale schema (`no such table` after another connection's CREATE; its `CREATE TABLE IF NOT EXISTS` then writes a duplicate). `SatsaviConnection.RefreshReadSnapshot` detects changes only through the WAL snapshot version; rollback mode needs the header change counter (offset 24) plus cache invalidation. WAL-switch case fixed in `0a4b161` | schema review | done (wave 2, ADR-0012) |
| W5.20 | After a DDL or non-local PRAGMA, a connection keeps the writer role (`retainForConnection: !_isDmlStatement`) until it next runs a reader (`SatsaviCommand.ExecuteReader` → `YieldWriterOwnership`) or closes; every other connection's writes fail Busy meanwhile. Release the role at the end of each autocommit statement | coordinator | done (wave 2, ADR-0013) |
| W5.21 | Planner: `SELECT t2.* FROM t1 JOIN t2 ON …` returns NULLs; a three-table ON chain loses rows; non-inlined correlated subqueries ignore the outer row; TableAgg `count`/`sum` fast path ignores ADD COLUMN defaults | front-end review | done (wave 2) |
| W5.22 | DML: single-column UPDATE fails on rows older than ADD COLUMN; `DELETE … LIMIT n OFFSET m` ignores OFFSET; `INSERT INTO t(rowid, …)` drops the rowid | front-end review | done (wave 2) |
| W5.23 | FTS column reads shifted by one (`SELECT title` returns body); `DEFAULT -3` does not parse in DDL | front-end review | done (wave 2; FTS hidden match column was exposed, not shifted) |
| W5.24 | View SQL and run-time re-prepared subqueries are not name-checked at prepare | front-end review | not started |
| W5.25 | DML (verified on `main` too): `INSERT INTO nosuch …` succeeds silently; NULL into an INTEGER PRIMARY KEY fails UNIQUE instead of allocating a rowid; `'abc'` accepted into an INTEGER PRIMARY KEY; `INSERT … SELECT` overwrites an existing key; constraint failures report `Error` not `Constraint`; parameters in a CTE of `INSERT … SELECT` bind NULL | public API review | done (wave 2; constraint errors now code 19 + extended code) |
| W5.26 | Concurrent `Open` can fail "Cannot validate database: Busy" | public API review | done (wave 2; .NET implicit Unix file lock, empty-file init deadlock, mid-load schema reload) |
| W5.27 | Now unused: `BindLiteralValue`, `SqlNormalizer.ComputeSqlHash`, some `SatsaviLimits` constants | public API review | done (wave 2; 15 unused public `SatsaviLimits` constants kept — public API) |
| W5.28 | Planner review: LEFT JOIN followed by another join returns wrong rows; DISTINCT/GROUP BY treat 12 and 12.0 as different; `count(*)` over a DISTINCT/grouped subquery ignores the inner DISTINCT/GROUP BY; `*` over an aliased subquery shows base-table columns; `EXISTS (SELECT 1 FROM t WHERE t.id > 5)` binds `t.id` to the outer table; `t.*` compiles to NULL outside RIGHT JOIN queries; subqueries cannot see outer CTEs | planner review | done (wave 2) |
| W5.29 | Arithmetic: integer `+` wraps on overflow instead of becoming REAL; window SUM over only NULLs returns 0 (SQLite: NULL) | planner review | done (wave 2) |
| W5.30 | Any REINDEX makes the next `PRAGMA integrity_check` fail ("Cannot materialize persistent index") | planner review | done (wave 2) |
| W5.31 | Collation: RTRIM, IN and DISTINCT ignore collation; a UNIQUE index on a NOCASE column enforces case-sensitive uniqueness | planner review | done (wave 3, format-7 files) |
| W5.32 | Performance check: parameterized ranges (`amount >= ?2 AND amount < ?3`) no longer use the `IndexCountRange` count path; re-run `ScaleQualification` | planner review | done (wave 2; range count ~11,950 → 18,700 ops/s) |
| W5.33 | Multi-statement scripts (`TryExecuteScriptNonQuery`) skip the snapshot refresh, so a read-only script can use a stale schema | storage wave 2 | done (wave 2) |
| W5.34 | Rollback mode re-reads every page on each read lock; keep the cache when the change counter is unchanged (measure first) | storage wave 2 | not started |
| W5.35 | Data integrity: `UPDATE` on an FTS table opens root page 1 and overwrites a `satsavi_master` row; FTS INSERT ignores an explicit rowid; INSERT with the wrong number of values is accepted | SQL surface wave 2 | done (wave 2) |
| W5.36 | Arithmetic/CAST: text operands treated as 0 (`1 + '1'` = 1); `MIN / -1` throws; `CAST(2.5 AS INTEGER)` stays 2.5; `CAST(x AS NUMERIC)` gives REAL; `CAST('abc' AS INTEGER)` stays text; `sum(x) OVER ()` = 0; `typeof(sum(x))` NULL | SQL surface wave 2 | done (wave 2) |
| W5.37 | `like()`/`glob()` as functions do not parse; `likelihood` constant unchecked; `json_extract` accepts bad paths; `json_array_length(number)` NULL (SQLite 0); date functions reject Julian days below 1,000,000; sum/total/avg use naive (not compensated) summation | SQL surface wave 2 | done (wave 3) |
| W5.38 | Test robustness: `GroupCommitCoordinatorTests.FileBackedConcurrentCommitsUseFewerDurabilityBarriersThanCommits` fails under heavy host load (passes 8/8 alone); make the assertion independent of scheduler timing | coordinator | done (wave 3; barrier test holds the first commit until writers queue) |
| W5.39 | Test dependency drift: REAL formatting is pinned to SQLite 3.50.4 (Microsoft.Data.Sqlite); the `sqlite3` 3.54 CLI prints 17 digits. Tests will change if the package is upgraded | SQL surface wave 2 | note |
| W5.40 | ATTACH is unsafe: data written to an attached database is never committed (lost on close; no cross-file atomic commit); attached databases lose indexes and triggers; index/trigger names are shared across schemas; `DROP TABLE aux.x` removes `main.x` from memory; unqualified names do not search attached databases; `ATTACH ':memory:'` creates `database.satsavi` in the working directory; `PRAGMA database_list` shows only main. Blocks TEMP (W0.7). Qualified `aux.x` no longer resolves to `main.x` (fixed) | coordination wave 2 | done (wave 3, ADR-0020: attached files commit with main; super-journal for multi-file rollback-journal commits; per-schema names; SQLite name resolution; `:memory:`/'' attachments; `database_list`; DETACH) |
| W5.41 | `sum(b)`/`count(b)` ignore an `ALTER TABLE ADD COLUMN … DEFAULT` value (W5.21 TableAgg item) | coordination wave 2 | done (wave 2) |
| W5.42 | Load-sensitive tests: `BackgroundWalCheckpoint_MultipleWritersShareSchedulerAndPreserveCommits` ("commit failed: Busy" twice under load, 20+ clean reruns), an allocation-limit test and a multi-process test (with W5.38) | coordination wave 2 | done (wave 3) except the multi-process test; self-join allocation test counted xUnit `Assert.Equal` inside the measured loop; the multi-process failure was a real lost commit, fixed in W5.75 |
| W5.43 | DML review: `c.rowid` wrong in joins and correlated subqueries; FTS column filters (`title:a`) return nothing; `WITH c AS (SELECT y …) SELECT * FROM c` returns extra columns; a non-integer PRIMARY KEY gets no unique index (duplicates accepted); `integrity_check` reports FK violations (SQLite does not); `Copy` opcode gave a wrong index key in upsert (worked around); AUTOINCREMENT does not fail with SQLITE_FULL at the max rowid; `INT PRIMARY KEY` treated as a rowid alias (SQLite: only `INTEGER`) | DML wave 2 | mostly done (wave 3): `INT PRIMARY KEY` alias is W5.46; `c.rowid` in joins is in W5.44 |
| W5.44 | Type affinity: comparisons do not apply column affinity (`category = 1` misses `'1'` in a TEXT column); an INTEGER inserted into a TEXT column stays INTEGER; integer vs REAL comparison wrong near 2^63 (also `max`); `UNION` keeps the first of 12/12.0 (SQLite keeps 12.0); `group_concat` over an ordered subquery loses the order; `t.rowid` in a join reads another column and bare `rowid` is NULL with a scalar subquery; REINDEX adds cleared entries to the change count. Collated index entries (NOCASE/RTRIM order) for UNIQUE NOCASE and collated seeks (owner approved, ADR + compatibility for existing files) | planner wave 2 | done (wave 3); large-number index order exact in format-7 files only |
| W5.45 | SQL follow-ups: TEXT/composite/WITHOUT ROWID primary keys now enforce uniqueness (in-memory unique index rebuilt on open; `integrity_check` flags existing duplicates); B-tree seek recorded the wrong child index and corrupted tables under growing upserts; explicit low rowids after a rollback overwrote rows; `integrity_check` no longer reports FKs; AUTOINCREMENT SQLITE_FULL; FTS column filters; `like()`/`glob()`/`likelihood`; JSON path grammar; compensated sums; date/time port of SQLite's date.c; `Copy`/`Move` Mem ownership | SQL follow-ups | done (wave 3) |
| W5.46 | `INT PRIMARY KEY` rowid alias (SQLite: only `INTEGER PRIMARY KEY`): changing it would misread existing files; ADR-0022 proposes a format bump plus per-table marker | SQL follow-ups | done (wave 3, ADR-0022; attached/temp tables included; schema format 6) |
| W5.47 | Data integrity: UPDATE of an `INTEGER PRIMARY KEY` or `rowid` does not move the row | SQL follow-ups | done (wave 3; rowid authoritative for old files, `integrity_check` flags mismatches) |
| W5.48 | `UPDATE OR REPLACE` against a unique index fails instead of replacing; FTS `col MATCH 'q'` searches all columns, `d('q')`/`d = 'q'` return nothing, `highlight()`/`snippet()` return NULL; malformed JSON returns NULL instead of an error; window frames use naive summation; `typeof(avg(x))` NULL; `CAST('a' AS BLOB)` NULL | SQL follow-ups | done (wave 3) except two streaming window fast paths without compensated sums (W5.57) |
| W5.49 | Performance regression: `production-benchmark-gate -SkipTiming` fails on concurrent autocommit (w2 1,461 / w4 1,592 / w8 1,775 / w16 1,961 B per commit vs limits 1,430 / 1,430 / 1,485 / 1,925; w4 3.27 and w8 3.41 reads per commit vs 3.25). Recover without loosening gates or reverting correctness fixes | coordinator | done (wave 3, ADR-0025; 126/126 measurements, limits unchanged; main baseline recorded in docs/perf/commit-path-2026-12.md) |
| W5.50 | After another connection's WAL commits grow the file, a connection's `PRAGMA page_count` and `integrity_check` use the old size and report false errors (`Interior page 2 has invalid right child 7`); data on disk is correct | perf wave 3 | done (wave 3) |
| W5.51 | `SatsaviCommand.Prepare` fails with `no such table` if the connection has not run a statement since another connection's `CREATE TABLE` (SQLite re-reads the schema and retries) | perf wave 3 | done (wave 3) |
| W5.52 | Lost write in WAL mode (also on `main`): `ConcurrentOpenTests` (WAL) intermittently reports `commit failed: Busy`, and sometimes a committed row is missing (96 expected, 95 found) — about 3 failures in 60 runs on the base | ATTACH wave 3 | done (wave 3, ADR-0026): WAL open scanned `-wal` before reading `-shm` and reconciled without the writer lock, republishing a shorter state and dropping a published commit; also fixed group-commit fsync failure leaving followers on discarded frames |
| W5.53 | Collated and exact (≥ 2^53) index key order: ADR-0023 proposes schema format 6 with a transactional rebuild of indexes when a file first needs it | affinity wave 3 | done (wave 3, ADR-0023 accepted: schema format 7, upgrade on first collated index/UNIQUE, full REINDEX or VACUUM, crash-tested) |
| W5.54 | `changes()` returns 0 after INSERT and `total_changes()` counts index entries; `group_concat(DISTINCT x)` and `json_group_array(DISTINCT x)` ignore DISTINCT; `b TEXT AS (expr)` without GENERATED ALWAYS does not parse; expression column names differ (`(- id)` vs `-id`); with min/max present the group key should come from the min/max row; `SAVEPOINT` outside a transaction does not start one; a subquery alias shadowing an outer alias binds to the outer table; UNIQUE constraints have no `sqlite_autoindex` catalog rows | affinity, ATTACH wave 3 | done (wave 3) except: autoindex catalog rows stay in memory (ADR-0028 proposed, needs a format bump ordered with ADR-0023); min/max only in ORDER BY does not pick the bare-column row |
| W5.55 | ATTACH/TEMP residuals: `integrity_check` covers main only; `PRAGMA aux.journal_mode` and similar apply to main; a crash right after super-journal creation can leave a harmless `-mj` file. Virtual tables, AUTOINCREMENT and ANALYZE statistics: done in W6.10 | ATTACH wave 3 | in progress |
| W5.56 | Allocation margin: `connection_open_close` now 59,952 B vs 60,000 limit (48 B headroom); failed once in ~10 full-suite runs. Reduce open/close allocation rather than raise the limit | ATTACH wave 3 | done (wave 3; `connection_open_close` 60,104 → 51,856 B, limit unchanged) |
| W5.57 | Rowid review: `max(id)`/`total(id)`/single-table `GROUP BY` fast paths read the key from the record (stale on unrepaired old files); non-alias `INT PRIMARY KEY` gets no affinity on INSERT; `last_insert_rowid()` leaks out of triggers; `UPDATE … FROM` updates a row once per matching join row; LEFT JOIN with FTS conditions in ON does not filter; `json_each` over a scalar returns no rows; JSON5 input rejected; `SELECT rowid` ignores a real column named `rowid`; `UPDATE satsavi_master` allowed; window `ORDER BY a, b` groups peers by `a` only; `ROWS n FOLLOWING` reads into the next partition; two streaming window sums uncompensated; `RecursiveTriggers` defaults to true (SQLite: off) | rowid wave 3 | done (wave 3) except: none listed remain open from this row |
| W5.58 | Small-gaps review: `last_insert_rowid()` moves when a row then fails a UNIQUE check; generated columns: NOT NULL/CHECK/UNIQUE not enforced, STORED values stale after UPDATE, `PRAGMA table_info` lists them (SQLite hides them); derived tables do not rename duplicate column names (`b:1`); result column names come from normalized SQL (lower-case, collapsed whitespace); RETURNING column names untested. Fixed along the way: UPDATE/DELETE with EXISTS or scalar subqueries failed with "ReadOnly" or changed nothing | small-gaps wave 3 | done (wave 3; generated-column constraints, STORED recompute, `table_xinfo`, `b:1` names, RETURNING names) |
| W5.59 | Collated-index review: format 4–6 files still order large numbers as doubles until upgraded; the upgrade rebuilds every index in one transaction (journal/WAL growth on large files); an index whose collation differs from the column's own is never used; unaudited planner paths (joins, IN/EXISTS probes, grouping, covering, windows, FK) skip collated indexes; `SELECT DISTINCT v … ORDER BY 1` without an index can return the REAL at −2^63 ties; a 50-row range `count(*)` scales with table size | collated index wave 3 | not started |
| W5.60 | ADR-0028 (persist autoindex catalog rows) needs its own format bump after format 7 | small-gaps wave 3 | needs decision |
| W5.61 | Remaining-SQL review: `table_info` reports view column types '' (SQLite 'BLOB'); `LEFT JOIN … WHERE f MATCH` returns rows (SQLite errors); EXPLAIN column names differ. Done: `json_each`/`json_tree` ids and container text (W6.6), window frames (GROUPS, EXCLUDE, FILTER, RANGE with DESC/NULL keys, every aggregate), windows over aggregates and outer joins | remaining-SQL wave 3 | in progress |
| W5.62 | Identifier-case review: `PRAGMA index_list` order and `index_xinfo` shape differ; function-name spelling lost in re-serialized view/subquery bodies. Done: duplicate column names, VALUES names and rows, unterminated literals, operator precedence, `NOT NULL`, row-value comparisons, NULLS FIRST/LAST and COLLATE in compound ORDER BY, LIMIT in scalar and EXISTS subqueries. Found: set operators ignore collation; a correlated column loses its affinity in a serialized subquery; `WHERE 0.5` is false. Fixed along the way: older builds could write a second `satsavi_sequence` row after reopen (AUTOINCREMENT rowid reuse) | identifier-case wave 4 | in progress |
| W5.63 | Data loss: R-tree tables (`rtree`, `rtree_i32`) and their rows were memory-only (gone on reopen, invisible to other connections, not rolled back) | virtual-table review | done (ADR-0030: definition row + `<name>_rowid` content table, schema format 5; id conflicts, id UPDATE, id-range DELETE and negative coordinates fixed). Open: 32-bit/i32 coordinate storage, `x0<=x1` constraint, column-count check, aux columns, own WAL commits reload the cache |
| W5.64 | Upsert DO UPDATE skipped NOT NULL, CHECK, STRICT types, foreign keys and UPDATE triggers; BEFORE INSERT triggers did not fire for conflicting rows | known-issues review | done (shares the UPDATE row body) |
| W5.65 | Hash joins treated rowid 0 as "no match" and dropped that row and every later match | known-issues review | done |
| W5.66 | Expressions differing only in string-literal case were merged (`v = 'a' AND v = 'A'`, GROUP BY, HAVING, aggregates, windows) | known-issues review | done (`ExpressionText`) |
| W5.67 | `RAISE(IGNORE)` did not skip the row, `RAISE(ROLLBACK)` did not parse, RAISE reported codes 2/3 instead of 1811; WHEN re-evaluated per body statement | known-issues review | done |
| W5.68 | DML on views: UPDATE wrote values into the wrong columns and looped forever on an empty view; INSERT ignored column lists and SELECT sources | known-issues review | done |
| W5.71 | REPLACE did not run foreign-key ON DELETE actions or checks (orphaned children), nor DELETE triggers with `recursive_triggers` on | known-issues review | done |
| W5.72 | A trigger that rewrote the row being updated left the outer cursor on a stale cell: later rows were skipped and columns read as NULL; changes made by BEFORE UPDATE triggers were overwritten | known-issues review | done |
| W5.73 | Upsert accepted an ON CONFLICT target without a matching unique constraint; `NULL IN ()` returned NULL | known-issues review | done |
| W5.74 | Parser gaps found by comparison: multi-word CAST types, `CREATE VIEW v(cols)`, parenthesized joins, aliases on DELETE and INSERT, several ON CONFLICT clauses, `group_concat(x ORDER BY y)`, CTE column lists over VALUES; invalid blob literals and `^` accepted | known-issues review | partly done (`Sql/SyntaxCoverageDifferentialTests.cs`); several ON CONFLICT clauses and `group_concat(x ORDER BY y)` remain |
| W5.75 | Lost commit: a WAL checkpoint refreshed its frame list before taking the writer lock and reset the log over another process's acknowledged commit (5 of 96 runs under load) | R-tree review | done (ADR-0031, `WalCheckpointRaceTests`; 144 of 144 runs) |
| W5.76 | Wrong reads: a reader that registered while a checkpoint was copying pages kept a snapshot of a WAL that was then reset | W5.75 follow-up | done (ADR-0031, `WalCheckpointRaceTests`) |
| W5.69 | `COUNT(DISTINCT x)` with GROUP BY is about 3.4x slower than SQLite, a materialized plain CTE count about 3.5x, covering-index residual filter 2x (10k rows, 2026-12-12) | engine comparison | not started |
| W5.70 | `tools/perf-summary.ps1` starts scenarios that need more rows than requested and discards every result when one fails | engine comparison | done (skips undersized scenarios, writes results as they arrive) |
| W5.78 | Primary-key lookups dropped every filter that is not a comparison (`WHERE active AND id = 5` ignored `active`; same for `NOT x`, functions, CASE, EXISTS) | truth-value tests | done |
| W5.79 | Conditions used the integer part only (`WHERE 0.5` false); `x IS TRUE` compared with 1; ORDER BY ignored on a rowid range with such a filter; joins over a covering index read unpositioned columns in NOT/CASE/functions | truth-value tests | done (`Sql/ConditionTruthDifferentialTests.cs`: 14 filters x 13 access paths) |
| W5.77 | Found while fixing windows and parsing: set operations ignored collation; outer columns lost their affinity and collation inside subqueries; invalid blob literals, unknown collations, duplicate WITH names, missing INDEXED BY indexes, misplaced aggregates and HAVING without aggregates were accepted; recursive CTE with `UNION` failed | window review | done (`Sql/CompoundAndCorrelationDifferentialTests.cs`); left: row-value assignment in UPDATE |
| W5.80 | Recursive CTEs: joining an earlier CTE, view or subquery read nothing; LEFT JOIN dropped unmatched rows; a subquery in the recursive term overflowed the stack and ended the process | W5.77 follow-up | done |
| W5.82 | JSON: values built by JSON functions were embedded as quoted text; `json_insert(doc, '$[#]', x)` and other paths from the end replaced the whole document; setting a key on a scalar destroyed it; `json_type` reported booleans as integer | W5.61 | done (`JsonEditor`, `Sql/JsonSubtypeDifferentialTests.cs`); binary JSONB blobs are not supported |
| W5.81 | Recursive CTEs were materialized before the outer query ran, so endless recursion under an outer LIMIT hung; ORDER BY, OFFSET and computed LIMIT of the recursion were ignored; several recursive parts failed | W5.77 follow-up | done (`RecursiveQueryDifferentialTests`) |
| W5.83 | Data loss: DELETE and UPDATE through an index on several columns checked only the first one, so `DELETE FROM b WHERE i = 2 AND j = 20` with an index on `(i, j)` removed every row with `i = 2`; range conditions on later or `DESC` columns missed rows; a WHERE subquery reading the same table saw earlier changes | differential review | done (`Sql/IndexedUpdateDeleteDifferentialTests.cs`: filters x index shapes x statements) |
| W5.84 | Wrong rows from index scans: `a = 2 AND b IS NULL` with an index on `(a, b)`, NULL parameters as keys, `DESC` range columns in joins; `count(*)` and GROUP BY shortcuts dropped EXISTS, arithmetic and bare-column filters; aggregates over joins dropped single-table filters | differential review | done (`Sql/IndexedUpdateDeleteDifferentialTests.cs`, `Sql/NullParameterDifferentialTests.cs`) |
| W5.85 | Derived tables in joins: merging captured names, lost filters under outer joins and doubled totals of grouped subqueries; a CTE or subquery named like a table used that table's indexes or rows; `SELECT *` sources lost column types; window clauses ignored renamed columns; USING with unnamed subqueries was a cross join; CTEs reading each other ended the process | differential review | done (`Sql/DerivedTableJoinDifferentialTests.cs`, `Sql/DerivedTableShadowingDifferentialTests.cs`) |
| W5.86 | `SELECT *` over two sources with the same name (`FROM (SELECT 1 AS id) t, t`) repeats the first source's columns | W5.85 follow-up | done |
| W5.87 | Found by random queries (about 1 in 40 was wrong): OR with a bare column looped forever; nested joins mixed values of two rows; FULL JOIN ignored WHERE, later joins and LIMIT; a CTE read twice was joined only with itself; CTEs missing in later UNION branches; in-memory `DESC` indexes missed rows after ANALYZE; `1.5` matched `1` in UNION and aggregated joins; FILTER in HAVING ignored; OFFSET before DISTINCT; `LIMIT 0` on ordered joins never ended | `tools/query-comparison` | done (`Sql/RandomQueryRegressionTests.cs`) |
| W5.88 | Writes compared with SQLite over whole databases: foreign keys were checked per row instead of per statement; indexes on virtual generated columns stored NULL; BEFORE triggers left stale index entries; `UPDATE ... FROM a JOIN b ON` ignored ON; upsert and OR clauses in triggers; `RandomWriteRegressionTests` | `compare_writes.py` | done |
| W5.89 | Data loss: an UPDATE that makes rows longer stopped at the first page split (1 of 20,000 rows changed) and reported success; large rows between large rows and indexes with short and long keys failed with `Full` | `compare.py` with `ROWS=240` | done (PR #26) |
| W5.90 | Names and merged subqueries: `SELECT * ... WHERE x IN (SELECT ...)` returned columns of both tables or repeated rows; views over views read another column; unqualified names in joins with subqueries; `GROUP BY` with `x.a` and `a`; `HAVING s LIKE 'a%'`; lost collations; aggregates of outer columns in subqueries (`RandomNameResolutionRegressionTests`) | `compare.py` | done |
| W5.91 | Sorts larger than memory split groups (spilled rows share a buffer, `CopyFromSortedRow`); rows served by the rowid cache gave other rows' values to fast column readers (`ReadPayload`) | `compare.py` with `ROWS=240` | done |
| W5.92 | Pages of dropped tables and of promoted index keys were never reused (`BTree.TreeRelease.cs`) | W5.89 follow-up | done |
| W5.93 | Full-text search followed none of FTS5's tokenizer, query, ranking or option rules; every random run differed | `compare_fts.py` | done |
| W5.94 | Joins read the whole inner table for every outer row when the condition was in WHERE (`FROM a, b WHERE a.x = b.x`), only a range, or the query was an aggregate without GROUP BY (no hash table, first-table filter applied last) | W5.91 follow-up | done: `JoinPredicatePlacement`, `InnerAccessPlanning`, `JoinAccessDifferentialTests`; the worst case went from over 40 s to 0.7 s |
| W5.95 | `DISTINCT` with OFFSET over a derived table, VALUES or table function skipped duplicates instead of rows (`EmitProjectedColumns`) | W1d.9 follow-up | done |
| W5.96 | Result aliases were unknown in ON and in subqueries; `x IN table` did not parse; scalar and IN subqueries with several columns used the first | `compare.py` | done |

### W6 — bug fixing plan (2026-12-13)
Order: data safety, wrong results, missing syntax, missing errors, reporting, speed. Each item starts with a failing
differential test; random comparisons and the full suite run at the end.

| ID | Item | Status |
|---|---|---|
| W6.1 | `commit failed: Busy` seen once in `GroupCommitCoordinatorTests.ExistingWriterObservesEveryPublishedConcurrentCommit` | done: `WalIndexFile.ReadState` could return an older state (`WalIndexStateReadTests`) |
| W6.2 | `INSERT INTO t(a, a) VALUES (1, 2)` stores the last value (SQLite: the first) | done |
| W6.3 | `LIMIT`/`OFFSET` with text, a fraction or NULL is accepted (SQLite: datatype mismatch) | done (`ExprCompiler.CompileRowCount`) |
| W6.4 | `UPDATE ... SET (a, b) = (...)`, also in upserts, does not parse | done (`Parser.ParseAssignments`) |
| W6.5 | Accepted without an error: unknown columns in views, nested aggregates, ON reading a later table, MATCH over an outer join, misplaced outer aggregates | done, except MATCH over an outer join or under OR (answered, SQLite refuses) and aggregates of outer columns next to window functions |
| W6.6 | `json_each`/`json_tree`: `id` and `parent` numbering, whitespace kept in containers | done: `id`/`parent` are JSONB offsets (`JsonbLayout`); also fixed on the way: `fullkey`/`path` quoting, escaped path keys (`$."a\"b"` was a bad path), first of duplicate keys (`JsonTableIdsAndPaths_MatchSqlite`) |
| W6.7 | `PRAGMA index_list` (order, origin, partial), `index_xinfo` columns, `pragma_index_list()` empty, column types and names of views | done, with every read-only `pragma_...()` function and an error for unknown table functions (`TableFunctions`) |
| W6.8 | Correlated subqueries over joins are several times slower than in SQLite | not started |
| W6.9 | `VACUUM` freed no space; `VACUUM INTO` copied free pages and was refused beside a reader | done (ADR-0032: `BTree.Compact`, `VacuumCompactionTests`, `VacuumCrashRecoveryTests`) |
| W6.10 | AUTOINCREMENT, FTS5/R-tree and ANALYZE in attached and temp databases (G26, W5.55) | done: `satsavi_sequence`, `satsavi_stat1` and content tables live in the table's database; `ANALYZE` resolves its target like SQLite (with a table or index target it still refreshes every statistic of that database; the `satsavi_stat1` layout differs from `sqlite_stat1` by design); `FROM aux.d('q')` parses (`AttachedAutoincrementDifferentialTests`, `AttachedVirtualTableDifferentialTests`, `AttachedAnalyzeDifferentialTests`) |
| W6.18 | Found during W6.10 (main database too): SELECT from a missing `schema.t` reports `no such table: t` (SQLite `schema.t`); `CREATE TABLE satsavi_sequence` once it exists reports "already exists" (SQLite: "object name reserved for internal use"); a derived-table column named `rowid` is not found from the outer query (G29) | not started |
| W6.12 | Found on the way: plain columns in an expression with an aggregate were empty (`name \|\| count(*)`, `HAVING a = 1`, `ORDER BY` a plain column); constants beside an aggregate were empty without rows; `excluded.x` in subqueries of an upsert; spill files stayed behind after a crash; `SELECT DISTINCT` over GROUP BY kept duplicates; `a IN (1, b), b` over a join returned `b` of another row; `json -> 0` returned a number; `%`, `&`, `<<` read `'1e2'` and `' 12'` wrongly; `length()` counted past a NUL; `LIMIT 0` after UNION, EXCEPT or INTERSECT returned every row; OFFSET past the last sorted group returned a NULL row; after a GROUP BY had loaded an index, EXISTS and `LIKE 'a%'` missed rows; a join with `LIKE 'a%'` over a covering index returned nothing | done (`AggregateSourceIsolation`, `RemainingGapDifferentialTests`) |
| W6.11 | Recheck of W5.13, W5.24, W5.59, G23 | W5.13: ten scripts with shared CTE cursors and nested changes match SQLite; W5.24 done (`NameResolver.CheckViewDefinition`); W5.59 and G23 not started |
| W6.14 | Data loss: ANALYZE, REINDEX, VACUUM and PRAGMAs that store a value skipped the writer gate, so ANALYZE on a connection with an older catalog removed a table that another connection had just created; it also waited without a timeout | done (`StatementClassifier`, `MaintenanceStatementCoordinationTests`) |
| W6.15 | Data loss: once a transaction had more changed pages than the cache holds (2,000), a cursor could keep the key and size of the previous page's row, so `CREATE INDEX`, UPDATE and DELETE on tables with about one row per page left wrong index entries. The journaled-page bitmap forgot all pages above 4,000 pages, hidden until `VACUUM` relied on it | done (`BtCursor.HasCachedCellInfo` reset on every page move, `FullPageCacheTransactionTests`; `Bitvec.SplitIntoSubranges`, `BitvecTests`) |
| W6.16 | `Busy` whatever the timeout: a commit without changed pages at the start of a WAL batch removed the page list of the whole batch (`WalIndexFile.WriteStagedFrameMap`), so joining writers failed. `Open` and schema reloads read from several snapshots and failed beside `DROP`, `CREATE` or `VACUUM` | done (`WalIndexFileTests.StagedBatch_KeepsItsFrameMapAfterACommitWithoutPages`; ADR-0033, `VacuumConcurrencyTests`) |
| W6.17 | A group-commit leader whose frame another batch made durable while it queued still took the writer role and fsynced the WAL again (seen as 2 barriers in `GroupCommitDurabilityBarrierTests`) | done (`WriterAdmissionQueue.TryAcquireUnless` checks again on admission; `WriterAdmissionQueueTests`) |
| W6.13 | Found by random sessions with transactions, reopened files, declared conflict rules, triggers and foreign keys: an index loaded in a transaction kept its rows after ROLLBACK; `c UNIQUE` without a type lost the rule (and became a numeric type) after a reopen; reading only the first row of `RETURNING` left the other rows unchanged and skipped triggers; `ON CONFLICT` on constraints was ignored; invalid definitions were accepted; `NULL` as a column constraint, several upsert clauses, expression targets, triggers without a timing, `new.rowid`, RAISE with an expression and RETURNING on views failed | done ([constraints-and-triggers.md](modules/compiler/constraints-and-triggers.md)) |
| W5.5 | `INSERT … SELECT` uses the old CTAS loop: wrong rows with aggregates/DISTINCT/LIMIT, crash with FROM-subquery; recursive CTE in `INSERT … SELECT` fails "no such table" | schema, tooling | done (wave 2) |
| W5.6 | Multi-row INSERT into an AUTOINCREMENT table fails with a UNIQUE error | tooling | done (wave 2, ADR-0019: `satsavi_sequence`; attached and temp databases in W6.10) |
| W5.7 | A subquery that fails at run time returns partial results without an error | schema review | done (wave 2) |
| W5.8 | `SELECT * FROM view` returns all base-table columns; `count(*)` on FTS returns 0 | schema review | done (wave 2) |
| W5.9 | FK actions (CASCADE, SET NULL, SET DEFAULT, RESTRICT) not enforced; FKs default ON (SQLite: OFF); `PRAGMA foreign_key_list` reports `NOACTION` | schema, tooling | done (wave 2, ADR-0014; FKs default OFF like SQLite) |
| W5.10 | `quote(2.0)` returns `2`; `sum()` overflow returns REAL (SQLite: "integer overflow"); `abs(-9223372036854775808)` returns max (SQLite: error); `substr()` with no args throws `IndexOutOfRangeException` | tooling, execution | done (wave 2; sweep also fixed printf, math, string functions, CAST(NULL AS TEXT)) |
| W5.11 | Stored schema SQL keeps a trailing `;` and `IF NOT EXISTS` (verify after W0.2) | tooling | done (wave 2) |
| W5.12 | A reader whose WAL snapshot is re-taken (W1c.2) runs a statement compiled against the schema it saw before | storage review | done (wave 2) |
| W5.13 | `ExecuteOpenDuplicate` shares one B-tree cursor between two slots; cached scalar-subquery value aliases the nested result row; trigger writes do not invalidate cursor caches | execution review | not started |
| W5.14 | RENAME COLUMN rewrote view and trigger SQL by token rules and changed equally named columns of other tables | schema review | done: uses come from the name resolver (`NameResolver.FindColumnUses`, `RenameColumnDifferentialTests`) |
| W5.15 | Strict benchmark gate: 8 concurrent writers allocate 1,371 B/commit vs 1,350 limit (macOS arm64; noisy host) — confirm on a quiet machine before deciding | tooling | not started |
| W5.16 | Cleanup: drop `InternalsVisibleTo("SatsaviDB.Desktop")`; `SatsaviConnection.DataChangeVersion` no longer read | tooling, execution | done (wave 2) |
| W5.17 | Owner decision: bump the schema format so older builds refuse files with trigger/FTS catalog rows (ADR-0005) | schema review | done (wave 2, ADR-0016: schema format 5 when trigger/virtual-table rows exist) |

Behavior changes to note in release notes: leaving WAL needs sole access (ADR-0003); TEMP is rejected;
after an exception the next `Step` restarts the statement from the beginning (ADR-0009); commands are not
pooled and a disposed command throws (ADR-0010); foreign keys default OFF and constraint failures raise
code 19 (ADR-0014); a failed statement rolls back only itself (ADR-0018); schema formats 5–7 are raised
only by the features that need them (ADR-0016, 0022, 0023); `recursive_triggers` defaults OFF; writes to
`satsavi_master` need `writable_schema`; TEMP and ATTACH follow SQLite (ADR-0020, 0021).

## W2 — Agent readiness and repo hygiene

| ID | Item | Status | Acceptance |
|---|---|---|---|
| W2.1 | Agent rules (`CLAUDE.md`, `AGENTS.md`), doc map, module docs for every area, `CODING.md`, `PROMPTS.md`, ADR index + ADR-0001, `testing.md`, `qualification/`, perf docs split, `scripts/check-{comments,doc-sizes}.sh` | done | `scripts/check-doc-sizes.sh` passes; 0 broken links |
| W2.2 | Comment migration: 2,289 comment lines (1,992 `///` XML docs, ~290 `//` and block comments). Move reasoning into module docs/ADRs area by area, then delete; then set `GenerateDocumentationFile` to false in `Directory.Build.props` (ADR-0001) | done (wave 4): 0 comments; XML doc generation off; public contract in `docs/public-api/`; `source-hygiene` CI job runs `check-comments.sh --all` and the IDE0005 build | `scripts/check-comments.sh --all` passes |
| W2.3 | README linked `docs/product-release-execution-plan.md` (never committed). Release process now documented in `docs/qualification/release-gate.md`; link fixed. Remaining dead refs: `docs/performance-audit-2026-07-17.md` (scale plan) and pre-restructure `SatsaviDB.Benchmarks/...` paths in `docs/perf/allocation-review/` (kept verbatim; noted in index) | in progress | No broken doc links |
| W2.4 | 41 nullable / xUnit1031 warnings in tests | done (test project warning-free; remaining NU1903 is the SDK's ILCompiler package advisory) | Test project builds warning-free |
| W2.6 | CLI (`docs/modules/console.md`): `-cmd` runs a file instead of a dot command; `.tables/.schema/.indexes/.import` interpolate unescaped user input into SQL; `.dump` emits views/triggers before their tables; failing SQL exits 0 without `--bail`. Studio runs SQL on the UI thread and uses engine internals | done (wave 1) | CLI fixes with tests; Studio uses only the public API |
| W2.5 | Unused/unlisted test code: `FileDbFixture`, `AsyncFileDbFixture` unused; `tools/SatsaviDB.{FixtureGenerator,LinqAudit,ListAudit}` not in `SatsaviDB.slnx` (audits use SDK hint paths) | done (wave 1) | Removed or added to the solution and building |

## W3 — Release `1.0.0-preview.1`

| ID | Item | Status | Acceptance |
|---|---|---|---|
| W3.1 | Choose and add a license (owner decision) | done (MIT) | `LICENSE` present; `PackageLicenseExpression` set |
| W3.2 | Run `tools/release-candidate-gate.ps1` end to end | not started | Green report attached to release notes |
| W3.3 | Add the release fixture directory (`docs/file-format-policy.md`), including a schema-format-7 file | not started | New immutable fixture + manifest committed |
| W3.4 | Release notes wording for power-loss: "simulated crash and device-loss qualified; physical power-loss qualification pending" unless physical evidence is validated | not started | Wording matches `docs/production-hardening.md` |
| W3.5 | Package smoke and publication | not started (needs owner approval to publish) | `tools/package-smoke.ps1` green; package pushed |

## W4 — Engine follow-ups

| ID | Item | Status | Acceptance |
|---|---|---|---|
| W4.1 | `COUNT(DISTINCT …)` is now differential-tested (`9b42b06`) but still excluded from benchmark rankings (`benchmarks/SatsaviDB.Benchmarks/Harness/Program.cs`, README) | done (wave 1) | Scenario restored with matching SQLite checksum |
| W4.2 | OPT-05 deeper B-tree traversal / indexed-write I/O amplification (`docs/perf/scale-optimization/`) | deferred (needs approval) | Design reviewed first |
| W4.3 | Decide whether an ADO.NET provider (`DbConnection`) belongs in v1 (Dapper / EF Core reach) | decided (ADR-0011: separate adapter package after the preview) | ADR accepted or rejected |
| W4.4 | Items from module docs' "Known issues and risks" sections | not started | Triaged into this plan |

## Approval-required work (do not start without a reviewed design)
Public async or streaming APIs; any file/WAL/index format or checksum change; transaction, locking, visibility,
sync or durability changes; lock-free storage structures; vectorized execution; global caches with
transaction-specific state; bulk index construction that changes failure or visibility semantics.

## Recommended order
W0 (all) → W1.1 → W1.2 → W1.4 → W2.1 → W1.5 → W2.2 (area by area, starting with Storage so durability reasoning is
captured first) → W2.3/W2.4 → W3 → W4.
