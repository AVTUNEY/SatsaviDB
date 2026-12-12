# SELECT code generation and the fast-path chain

**Purpose.** Owns the two compiler tiers and the dispatch that decides which emitter writes the VDBE program for a SELECT. Also hosts the generic nested-loop emitter, projection/DISTINCT/LIMIT emission and EXPLAIN.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/CodeGeneration/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Called by `SqlStatementCompiler.Compile`. Uses every other planning sub-area plus `ExprCompiler`, `VdbeBuilder`, `CompoundSelectCompiler` (Compiler/Select).

## Key types and files

| Type / method | File | Role |
|---|---|---|
| `PhysicalPlanCompiler.Compile` / `TryCompile` / `CompileFallback` | `PhysicalPlanCompiler.cs` | Tier-1 entry and dispatch. `CompileFallback` (skip tier 1) is only called from `Compiler/CompilerConsistencyTests.cs` |
| `PhysicalSelectCompiler.EmitSelect` | `PhysicalSelectCompiler.cs` | Tier-2 entry; the generic join loop lives inline here |
| `TryCompilePhysicalFastPath` and friends | `PhysicalSelectCompiler.FastPathCompilation.cs` | Tier-2 fast-path chain |
| `TryCompileConstantRowProjection`, `TryCompileConstantDerivedTableProjection` | `PhysicalPlanCompiler.ConstantRow.cs` | `SELECT <constants>` and `SELECT ... FROM (SELECT <constants>)` |
| `CanCompileSimpleTableProjection`, `TryBuildProjectionColumns`, `ResolveOrderByOutputReferences` | `PhysicalPlanCompiler.Projection.cs` | Tier-1 shape gate and column mapping |
| `EmitOutputColumns`, `SetColumnNames` | `PhysicalPlanCompiler.ProjectionOutput.cs` | Tier-1 row output |
| `EmitLimitSetup/BeforeRow/AfterRow`, `CanCompileSimpleLimit` | `PhysicalPlanCompiler.LimitEmitter.cs`, `.LimitAnalyzer.cs` | Tier-1 LIMIT/OFFSET |
| `EmitPhysicalDirectProjectionResult`, `EmitPhysicalOrderedResultDrain`, `EmitPhysicalFullOuterUnmatchedRows` | `PhysicalSelectCompiler.ProjectionEmission.cs` | Tier-2 row output, sorter drain, FULL JOIN tail |
| `TryCompilePhysicalDistinctIndexShortcut` | `PhysicalSelectCompiler.DistinctCompilation.cs` | DISTINCT answered from an index |
| `AnalyzePhysicalResultShape` | `PhysicalSelectCompiler.ResultShapeAnalysis.cs` | Expands `*`, resolves named windows, flags aggregate/window |
| `ExpandResultColumns` | `PhysicalSelectCompiler.ResultEmission.cs` | `*` expands over every source; `alias.*` (parsed as an `ExprKind.Star` expression with `TableName`, or `ResultColumn.TableStar`) over the matching source |
| `CompileExplain` | `PhysicalSelectCompiler.Compiler.Explain.cs` | `EXPLAIN` and `EXPLAIN QUERY PLAN` |
| Cursor helpers | `PhysicalSelectCompiler.CursorReferenceAnalysis.cs` | Whether an inner cursor is used only for rowid, etc. |
| Unrelated hosted helpers | `...Compiler.DdlReconstruct.cs` | Used by DDL compilers |

## Flow

### Choosing a path
See [README.md](README.md#end-to-end-flow) for the full ordered lists. Rules that hold across both tiers:
1. First matching `Try*` wins; there is no cost comparison between emitters.
2. Tier 1 handles only one base table (or a single VALUES/TVF/subquery/constant source), no joins, no windows, and aggregates only in the shapes `AggregatePlanner` recognises. Everything else falls to tier 2 (or `CompoundSelectCompiler` for compounds).
3. Tier 1 rejects with a `rejectionReason` string, which is discarded by `PhysicalPlanCompiler.Compile` (only the `TryCompile(..., out reason)` overload exposes it).

### Tier-2 fast-path chain (`TryCompilePhysicalFastPath`)
`TryCompileSimpleCountStar` -> `TryCompileSimpleTableAggregates` -> `TryCompileThreeBucketCaseCount` -> (window queries) `TryCompileStreamingBoundedRowsSumWindow`, `TryCompileStreamingLagLeadDiffWindow`, `TryCompileStreamingRankDenseRankWindow`, `TryCompileStreamingPartitionedRowNumberWindow`, `TryCompileStreamingOrderedRunningWindow` -> `TryCompileIndexedCountGroupBy`. Recursive-CTE counter fast paths run earlier, before sources are opened.

ORDER BY ordinals over `*`/`t.*` are replaced by the expanded column (`SelectNormalizer.ResolveOrdinalsOverStar`, also run at the start of `TryCompile`); if a source's columns are unknown, tier 1 rejects the query (`HasOrdinalOverStar`) and tier 2 resolves the ordinal after expansion (`ResolveOrderByAliases`).

### Generic non-aggregate loop (`EmitSelect`, `!isAgg` branch)
1. Compile LIMIT and OFFSET into registers; `IfNot limit -> limitZeroLabel` exits immediately for LIMIT 0.
2. Single-table shortcuts (DISTINCT index, only when each column's collation equals the index key collation; ordered index, rowid equality/range, index access, multi-point, LIKE prefix). Each emits a full program and returns.
3. `AnalyzePhysicalJoins` ([joins.md](joins.md)); split WHERE into `earlyWhere` (only outer cursor) and `lateWhere` (`SplitWhereForCursor`); extract an FTS5 `MATCH` into an `FtsScan`.
4. `PlanPhysicalOuterAccess` picks how the outer table is read (index, IN-value ephemeral, rowid range, or full scan).
5. `EmitInnerJoinLoopHeads` emits one nested loop per inner cursor (rowid probe, index probe, hash probe or `Rewind`), each followed by its ON check ([joins.md](joins.md)).
6. `lateWhere` jumps to `skipLabel`. Covered-column register caches (`predicateColumnRegs`) let predicates read index columns without touching the table.
7. Output: sorter insert (with optional `SorterCheck`/`SorterCheckColumnProduct` top-K pruning for literal LIMIT without OFFSET/WITH TIES), or direct projection with OFFSET countdown, DISTINCT via a key record (`DistinctKeyEmission.EmitKeyRecord`: `MakeRecord` with `DistinctKeyRecord`, so `12` and `12.0` and, per column collation, NOCASE/RTRIM variants give one key) plus `EphHas`/`EphAdd`, and `DecrJumpZero` on the limit.
8. `EmitPhysicalJoinLoopTail` closes the inner loops (`EmitInnerJoinLoopTails`, which re-enters the body for LEFT JOIN null rows) and advances the outer cursor; the non-skip branches then emit FULL JOIN unmatched rows.

### DISTINCT over several index ranges
Tier 1 allocates the DISTINCT set inside `EmitProjectedColumns`, once per emitted row loop, so the unrolled multi-point and LIKE-prefix emitters would get one set per value; `TryCompile` rejects DISTINCT for those access kinds. Tier 2's `TryCompilePhysicalIndexMultiPoint` has no DISTINCT handling and is skipped for DISTINCT queries.

### LIMIT/OFFSET conventions
- Tier 1 only compiles LIMIT/OFFSET that are non-negative integer literals and refuses `WITH TIES` (`CanCompileSimpleLimit`). When a sorter is used, limit/offset are applied in `EmitSortDrain` instead of per row.
- Tier 2 compiles any expression into registers. With DISTINCT, OFFSET is counted down after the de-duplication check (`EmitPhysicalDirectProjectionResult` `offsetAfterDistinctReg`; LEFT JOIN null rows go through the same code). The single-table rowid-range, index and multi-point shortcuts have no DISTINCT handling and are skipped for DISTINCT queries; tier 1 rejects unsorted DISTINCT with OFFSET.

## Invariants

- Every emitter starts with `Init`, jumps to a `Transaction`, and ends with `Halt` plus `SetNumCols`/`SetColName` (`EmitProgramHeader`, `EmitPhysicalResultMetadata`).
- Tier-1 emitters use fixed cursor numbers (table 0, index 1, sorter 2). Tier-2 allocates cursors from `cursorCount`.
- Tier 1 emits `Noop` with P4 `"physical-plan compiler"` (`PhysicalPlanCompiler.Marker`), tier 2 `"general select compiler"` (`PhysicalSelectCompiler.CompilerMarker`).
- Column names: tier 1 uses `Alias ?? ExprToSql(expr)` per column; tier 2 uses `EmitPhysicalResultMetadata` from the expanded result list.

## Process-wide state

`AnalyzePhysicalResultShape` rents and returns a dictionary from the static `WindowDictionaryPool` within one call. Nothing else.

## Tests

`Compiler/PhysicalPlanCompilerTests.cs` (about 76 tests of tier-1 shapes; path assertions use the tier-1 marker), `Compiler/SelectPipelineTests.cs`, `Sql/LimitPushdownTests.cs`, `Sql/WithTiesTests.cs`, `Sql/QueryTests.cs`, `Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Performance/ApiAllocationBaselineTests.cs`, `Performance/ConfirmedPerformanceRegressionTests.cs`.

## How to change it

**Adding a specialised fast path**
1. Decide the tier. Single-table shapes that `LogicalPhysicalPlanBuilder` can plan belong in tier 1 (`PhysicalPlanCompiler.TryCompile` switch, or an `AggregatePlanner` matcher). Joins, windows, CTEs belong in tier 2 (`TryCompilePhysicalFastPath` or the single-table shortcut block in `EmitSelect`).
2. Detect the shape in a `CanCompile*`/`TryGet*` method that rejects, at minimum: `Distinct`, `WithTies`, non-literal or present `Offset`, `Having`, window functions, partial indexes (`IndexInfo.WhereExpr != null`), collated columns, and nullable key columns unless NULLs are handled explicitly.
3. Emit a complete program and return `true`; do not fall through after emitting anything.
4. Place the call before any broader path that would also match, and after any narrower one.
5. Tests: add SQLite differential cases (`SqliteSemanticDifferentialTests`) covering NULLs in key and payload, duplicate keys, collation, DISTINCT, ORDER BY, LIMIT/OFFSET; add an equivalence test that compares results with the shape slightly perturbed so the general path runs (for example add `+ 0` to a column); add an allocation/performance case in `Performance/` if the motivation is speed.
6. EXPLAIN shows the tier (marker) but not which emitter ran; assert on a distinctive opcode instead.

**Changing the generic loop**: `EmitSelect` is one long method with label bookkeeping shared across local arrays (`PhysicalJoinAnalysis`); join loops themselves live in `JoinLoopEmission.cs`. Change one branch at a time and run `JoinTests`, `LimitPushdownTests`, `WithTiesTests`.

## Known issues and risks

- **FULL JOIN tail only in one branch.** `EmitPhysicalFullOuterUnmatchedRows` is called only in the direct, non-`canSkipSorter` branch of `EmitSelect`. The `canSkipSorter` branch and the sorter branch do not call it. Unverified whether `TrySkipSorterForRowidPreservingJoin` or the sorter tail can be reached with a FULL JOIN; a probe with `ORDER BY a.id` returned correct rows.
- **Empty branch for composite-index ordering.** `if (matchingCompositeIndex != null) { }` in `EmitSelect` inserts nothing into a sorter and relies on `EmitPhysicalOrderedResultDrain` re-reading through `indexCursorForOrder`.
- **Double normalisation.** `TryCompile` normalises the caller's `Select` in place; on rejection `EmitSelect` normalises it again. All rewrites must be idempotent.
- `CompileFallback` is test-only.
- **EXPLAIN mismatch.** EXPLAIN QUERY PLAN describes the logical/`SelectPlanBuilder` plan of the un-normalised query, not the emitter that ran ([core-models.md](core-models.md)).
