# Aggregation

**Purpose.** Compiles aggregate SELECTs: scalar aggregates, GROUP BY (streaming over an index, hash `GroupAgg*` opcodes, or sorter-based), HAVING, and a set of count/sum fast paths.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Aggregation/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Tier 1 (`PhysicalPlanCompiler.TryCompile`) and tier 2 (`CompilePhysicalAggregateSelect` from `EmitSelect`). Uses `ExprCompiler.Aggregates`, `SqlCompilerUtilities.CollectAggCalls`, runtime opcodes `TableAgg`, `GroupAggOpen/Step/Rewind/Load/Next`, `IndexCountRange`, `Count`.

## Key types

| Type / method | File | Role |
|---|---|---|
| `AggregatePlanner` (nested in `PhysicalPlanCompiler`) | `PhysicalPlanCompiler.AggregatePlanner.cs` | Tier-1 shape matchers: `TryMatchGroupedAggregate`, `TryMatchCountStarAggregate`, `TryMatchTableAggregate`, `TryMatchFilteredAggregate`; spec builders `TryBuildGroupAggSpec`, `TryBuildTableAggSpec`; `FindFirstFullIndex` |
| `AggregateEmitter` | `PhysicalPlanCompiler.Aggregates.cs` | Tier-1 emitters: `EmitCountStarAggregate` (`Count` opcode, on the first non-partial index if any), `EmitTableAggregate` (`TableAgg`), `EmitGroupedAggregate` (`GroupAgg*` + optional sorter) |
| `FilteredAggregateEmitter` | `PhysicalPlanCompiler.FilteredAggregateEmitter.cs` | Tier-1 scalar aggregates with WHERE over every `AccessKind`; `TryEmitIndexedCountStar` (`IndexCountRange`) |
| `TryCompileCaseBucketCount` | `PhysicalPlanCompiler.CaseBucketAggregate.cs` | `SUM(CASE WHEN col < k THEN ..)`-style three-bucket counts |
| `CompilePhysicalAggregateSelect` | `PhysicalSelectCompiler.AggregateCompilation.cs` | Tier-2 dispatcher |
| `AnalyzePhysicalAggregateShape` | `PhysicalSelectCompiler.AggregateShape.cs` | Classifies result columns, hidden aggregates inside expressions and HAVING, FILTER slots |
| `AnalyzePhysicalAggregateStreamingPlan`, `AnalyzePhysicalAggregateExecutionModes`, `AnalyzePhysicalAggregateJoinState` | `PhysicalSelectCompiler.AggregatePlanning.cs` | Strategy decisions |
| Streaming, hash, grouped, no-group emitters | `...StreamingAggregateCompilation.cs`, `...GroupedAggregateFastPaths.cs`, `...GroupedAggregate*.cs`, `...NoGroupAggregateCompilation.cs` | Tier-2 bytecode |
| `TryCompilePhysicalNoFromSelect` | `PhysicalSelectCompiler.ScalarCompilation.cs` | `SELECT` without FROM (non-aggregate) |

## Flow

### Tier 1 (single base table, in order inside `TryCompile`)
1. Grouped: GROUP BY present, no HAVING, no DISTINCT, no LIMIT/OFFSET, physical root `Project <- [Sort] <- Aggregate <- table`. Emits a full table scan with WHERE filter, `GroupAggStep` per row, and a sorter if ORDER BY maps to result columns.
2. `count(*)` with no WHERE/ORDER/LIMIT: `Count` opcode on the table or the first non-partial index.
3. Table aggregate with no WHERE: one `TableAgg` opcode.
4. Filtered scalar aggregate (WHERE, no ORDER/LIMIT): optionally swap to a covering index; for `count(*)` try `TryEmitIndexedCountStar` (table-scan `TableAgg` with an int64 count spec, or `IndexCountRange` over an index seek/range); otherwise `FilteredAggregateEmitter.Emit` per access kind.

### Tier 2 (`CompilePhysicalAggregateSelect`)
1. Shape analysis, join state, streaming plan, execution modes.
2. Streaming GROUP BY (`IsStreamingGroupBy`) when one table, GROUP BY of plain columns that are a prefix of some full, non-partial index (no WHERE), or follow an equality prefix chosen by `AccessPathPlanner` (with WHERE), and ORDER BY absent or equal to GROUP BY.
3. Hash GROUP BY fast path (`EmitHashGroupByFastPath`) when one table, not streaming, no wrapped aggregates, no FILTER, no DISTINCT, every group key projected.
4. Otherwise `EmitPhysicalGroupedAggregateSelect` (sorter-based grouping, joins, HAVING with hidden aggregates) or `EmitPhysicalNoGroupAggregateSelect`.
5. ORDER BY over aggregate output goes through a sorter (`EmitPhysicalAggregateOrderedResultDrain`).

The earlier tier-2 fast-path chain also handles `TryCompileSimpleCountStar`, `TryCompileSimpleTableAggregates`, `TryCompileThreeBucketCaseCount`, `TryCompileIndexedCountGroupBy` ([code-generation.md](code-generation.md)).

`SelectPlanBuilder` always labels grouped aggregates `Hash` and global ones `Scalar`; the label is not what tier 2 executes.

## Invariants

- `TryEmitIndexedCountStar` requires `RemainingTerms.Count == 0` before using `IndexCountRange`, i.e. it trusts the index bounds to be the whole WHERE. Other `FilteredAggregateEmitter` paths evaluate the full `select.Where` per row (`EmitWherePredicate`).
- A GROUP BY with no aggregates reaches this area only when some group key is not projected; otherwise `QueryOptimizer.NormalizeGroupByWithoutAggregates` turns it into DISTINCT first ([access-paths.md](access-paths.md)).
- Group boundaries in the sorter-based and streaming emitters (`EmitGroupedSorterDrainLoop`, `StreamingAggregateCompilation`) compare keys with `NeNull`, so NULL keys form their own group and NULL to non-NULL is a change.
- OFFSET in `EmitHavingAndResult` (`ResultEmission.cs`) skips only the current group's row; LIMIT exhaustion jumps to the caller's end label.

## Process-wide state

None in this folder. Runtime aggregate state is pooled in Execution (`AggSlotPool`, see `Execution/AggSlotPoolTests.cs`).

## Tests

`Compiler/PhysicalPlanCompilerTests.cs` (count, table and filtered aggregates), `Compiler/SelectPipelineTests.cs`, `Sql/QueryTests.cs`, `Sql/SqliteDifferentialTests.cs` (`GROUP BY age`), `Execution/AggSlotPoolTests.cs`, `Performance/ConfirmedPerformanceRegressionTests.cs`.

## How to change it

- New aggregate fast path in tier 1: add a matcher to `AggregatePlanner` that inspects the physical tree, add its call in `TryCompile` before the more general matchers, and emit with `PhysicalCompileSession`.
- New aggregate function in `GroupAgg*` or `TableAgg`: extend `ToGroupAggFastKind`/`ToFastAggregateKind` and the runtime spec handling; unknown names must make the spec builder return false so the general path runs.
- Always add differential cases with NULL group keys, NULL aggregate inputs, empty tables, `count(col)` vs `count(*)`, and a partial index present on the group column.

## Known issues and risks

All reproduced with the Release build.
- **`= NULL` counted via index.** With an index on `n` and two NULL rows, `SELECT count(*) FROM t WHERE n = NULL` returns 2 (0 without the index). `FilteredAggregateEmitter.TryEmitIndexedCountStar` compiles the key and `SeekGE`s without an `IsNull` check, and `IndexCountRange` counts the NULL entries. The same applies to a bound parameter that is NULL.
- **Range counts include NULLs.** `count(*) WHERE n < 20` returns 4 instead of 2 (same emitter, `else Rewind` branch). See [access-paths.md](access-paths.md).
- **IN lists double-count.** `count(*) WHERE n IN (12, 12, 13)` returns 3 (`FilteredAggregateEmitter.EmitIndexMultiPoint` has no de-duplication and no NULL-key check).
- **Collation.** On a `COLLATE NOCASE` column with 'Abc','abc','ABD', `SELECT name FROM t GROUP BY name ORDER BY 1` returns four groups with and without an index (SQLite merges 'Abc'/'abc'), which is wider than planning. Planning-specific: once an index on `name` exists the same query returns `NULL, ABD, Abc, abc`, i.e. the ORDER BY is satisfied in binary index order instead of NOCASE order.
- **Filtered aggregates re-check WHERE.** `FilteredAggregateEmitter.EmitWherePredicate` evaluates the whole `select.Where` per row, which is why `sum(id) WHERE n < 20` is correct while the `IndexCountRange` count above is not.
- **Tier-1 grouped emitter ignores LIMIT only by guard.** `TryMatchGroupedAggregate` rejects LIMIT/OFFSET/HAVING/DISTINCT, and `EmitGroupedAggregate` has no code for them; loosening the matcher without adding emission would silently drop those clauses.
