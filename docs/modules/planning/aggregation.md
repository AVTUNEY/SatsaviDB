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
3. Table aggregate with no WHERE: one `TableAgg` opcode. `TableAgg` reads raw records, so a column with a missing-field default (added by `ALTER TABLE ADD COLUMN ... DEFAULT`) disables it.
4. Filtered scalar aggregate (WHERE, no ORDER/LIMIT): optionally swap to a covering index; for `count(*)` try `TryEmitIndexedCountStar` (table-scan `TableAgg` with an int64 count spec, or `IndexCountRange` over an index seek/range); otherwise `FilteredAggregateEmitter.Emit` per access kind. The int64 count spec is only built for a column that can hold nothing but integers and NULL (rowid alias, or INTEGER/INT in a STRICT table; `ColumnHoldsOnlyIntegers`): when the runtime meets any other value it falls back to an unfiltered `TableAgg`, which counted every row.

### Tier 2 (`CompilePhysicalAggregateSelect`)
1. Shape analysis, join state, streaming plan, execution modes.
2. Streaming GROUP BY (`IsStreamingGroupBy`) when one table, GROUP BY of plain columns that are a prefix of some full, non-partial index (no WHERE), or follow an equality prefix chosen by `AccessPathPlanner` (with WHERE), and ORDER BY absent or equal to GROUP BY.
3. Hash GROUP BY fast path (`EmitHashGroupByFastPath`) when one table, not streaming, no wrapped aggregates, no FILTER, no DISTINCT, every group key projected.
4. Otherwise `EmitPhysicalGroupedAggregateSelect` (sorter-based grouping, joins, HAVING with hidden aggregates) or `EmitPhysicalNoGroupAggregateSelect`.
5. ORDER BY over aggregate output goes through a sorter (`EmitPhysicalAggregateOrderedResultDrain`).

The earlier tier-2 fast-path chain also handles `TryCompileSimpleCountStar`, `TryCompileSimpleTableAggregates`, `TryCompileThreeBucketCaseCount`, `TryCompileIndexedCountGroupBy` ([code-generation.md](code-generation.md)).

`SelectPlanBuilder` always labels grouped aggregates `Hash` and global ones `Scalar`; the label is not what tier 2 executes.

## Plain columns beside aggregates
`AggregateSourceIsolation.Apply` (`Compiler/Select/`, run by `SelectNormalizer`) splits a SELECT when an expression with
an aggregate also reads a plain column, or when HAVING or ORDER BY reads a plain column that is neither a group key nor a
result, or when DISTINCT is used and some group key is not a result. The aggregates, group keys and plain columns become columns of an inner SELECT, and the expressions, HAVING (as
WHERE), ORDER BY, DISTINCT and LIMIT run on its rows. The optimizer must not undo this: `CollapseSingleDerivedWrappers`
and the push into HAVING ask `AggregateSourceIsolation.IsNeeded` first. Without GROUP BY and without rows, plain result
columns are evaluated with every cursor on a NULL row (`EmitBareColumnsWithoutRows`), so constants keep their value.

## Invariants

- `TryEmitIndexedCountStar` uses `IndexCountRange` only when every WHERE conjunct is a term of the access path (`WhereFullyCoveredByAccessPath`; `RemainingTerms` lists only sargable terms, so an expression conjunct such as `amount * 1 < 30` used to be dropped). The only remaining terms it accepts are both range bounds given as parameters (`OnlyParameterRangeBoundsRemain`, the `category = ?1 AND amount >= ?2 AND amount < ?3` shape): it then applies the indexed columns' comparison affinity to the seek and stop keys (`Opcode.Affinity`) and exits with count 0 when a bound is NULL, and it declines unless every key column has numeric affinity, so the result matches the per-row comparison of the general path. Other `FilteredAggregateEmitter` paths evaluate the full `select.Where` per row (`EmitWherePredicate`).
- Collation (W5.31): GROUP BY keys group by their collation (explicit COLLATE, else the column's;
  `GroupKeyCollations`). A collated key disables the tier-1 grouped matcher (`AggregatePlanner.HasCollatedExpression`),
  streaming, hash and join-hash grouping; the sorter-based path sorts with the collations (`SorterOpen` P4.P) and
  detects group changes with `NeNull` carrying the collation (`EmitGroupKeyChangeJump`). The output key comes
  from the same row as the bare columns (below).
  `min`/`max` and `count`/`sum`/`total`/`avg(DISTINCT ...)` over a NOCASE or RTRIM argument run as
  `min__nocase`, `__count_distinct__rtrim`, ... (`AggregateCollationSuffix`, `AggregateFunctions.RegisterCollatedVariants`),
  which compare with `VdbeMem.Compare` and hash folded text; tier 1 rejects such queries (`HasCollatedAggregate`)
  and `TryCompileSimpleTableAggregates` declines them. Aggregate ORDER BY terms (including ordinals and aliases)
  sort with the result expression's collation (`OrderByTermCollation`).
- Bare columns (result expressions that are neither aggregates nor group keys) and projected group keys follow
  SQLite's accumulator rule: they are loaded from the first row of the group, and afterwards from every row on
  which the last distinct `min`/`max` aggregate (in SQLite's order: result columns, ORDER BY, HAVING;
  `LastMinMaxAggregateKey`) did not skip. Aggregates that appear only in ORDER BY or HAVING are computed as
  hidden aggregates (`DetectHiddenHavingAggregates`); ORDER BY-only aggregates used to be compiled as scalar
  calls on the exhausted cursor. In a SELECT that is not an aggregate (no GROUP BY, no aggregate in the result
  or HAVING) an aggregate in ORDER BY fails with "misuse of aggregate: f()" (`NameResolver.CheckOrderByAggregates`). The aggregate reports that through
  `SatsaviAggContext.SkipBareColumnLoad` (set like SQLite's `sqlite3SkipAccumulatorLoad`: not a new best, or
  NULL once a best exists), and `Opcode.AggSkipsBareColumns` jumps over the load. The sorter drain
  (`EmitGroupedSorterBareColumnLoad`, deep `Copy`, because the source registers are reused) and the no-group
  path (`EmitNoGroupAggregateRowSteps`, first row via `Once`) implement it (`Sql/BareColumnAggregateDifferentialTests.cs`).
  Not covered: a min/max that appears only in ORDER BY does not decide (the group's first row is used), and
  with ties SQLite's choice can depend on its plan (the min/max optimisation reads one index row).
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
- **Filtered aggregates re-check WHERE.** `FilteredAggregateEmitter.EmitWherePredicate` evaluates the whole `select.Where` per row, which is why `sum(id) WHERE n < 20` is correct while the `IndexCountRange` count above is not.
- **Tier-1 grouped emitter ignores LIMIT only by guard.** `TryMatchGroupedAggregate` rejects LIMIT/OFFSET/HAVING/DISTINCT, and `EmitGroupedAggregate` has no code for them; loosening the matcher without adding emission would silently drop those clauses.
