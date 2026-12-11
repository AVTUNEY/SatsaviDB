# Query planning and SELECT code generation

**Purpose.** Turns a parsed `Select` AST into a VDBE program. The area holds the rule-based rewrites (`QueryOptimizer`, join reorder rules), access-path choice (rowid, index, covering index), join ordering, and the many specialised emitters that write bytecode directly for recognised query shapes.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/**`, all in namespace `SatsaviDB.Compiler`. Most code lives in two large `static partial` classes:
- `PhysicalPlanCompiler` (files named `PhysicalPlanCompiler.*.cs`): the first compiler tier.
- `PhysicalSelectCompiler` (files named `PhysicalSelectCompiler.*.cs`): the second, general tier.

**Depends on / used by.**
- Called from `SqlStatementCompiler.Compile` (`src/SatsaviDB/Compiler/SqlStatementCompiler.cs`) for every `Select`, and from `PhysicalSelectCompiler.CompileExplain` for `EXPLAIN`.
- Uses `Binder`, `LogicalOptimizer` and `LogicalPhysicalPlanBuilder` from `src/SatsaviDB/Compiler/Logical` and `Binding`, `ExprCompiler` from `Compiler/Expressions`, `VdbeBuilder` and opcodes from `Execution`, `DatabaseSchema` / `IndexInfo` / `TableInfo` from `Compiler/Schema`. Those areas are documented separately.
- `PhysicalSelectCompiler` also hosts helpers used by DML/DDL compilers: `EmitStrictTypeChecks`, `EmitCheckConstraints`, `EmitForeignKey*Check` (`CodeGeneration/PhysicalSelectCompiler.Compiler.Constraints.cs`), `ReconstructCreateTableSql` (`...Compiler.DdlReconstruct.cs`), `SetupDmlCtes` (`Sources/PhysicalSelectCompiler.Compiler.Cte.cs`).

## End-to-end flow

```
SqlStatementCompiler.Compile(Select)
  -> PhysicalPlanCompiler.Compile
       1. TryCompile (tier 1)                      -> done if true
       2. select.Prior != null -> CompoundSelectCompiler.Compile
       3. PhysicalSelectCompiler.EmitSelect (tier 2)
```

### Tier 1: `PhysicalPlanCompiler.TryCompile`
File: `CodeGeneration/PhysicalPlanCompiler.cs`. Order of attempts (first match wins):
1. On the raw AST (only `ResolveOrderByOutputReferences` applied): `TryCompileConstantRowProjection`, `TryCompileConstantDerivedTableProjection`, `TryCompileValuesSourceProjection`, `TryCompileTableValuedFunctionCountStar`, `TryCompileTableValuedFunctionProjection`, `TryCompileSubquerySourceProjection`.
2. `SelectNormalizer.NormalizeForCompilation` (`src/SatsaviDB/Compiler/Select/SelectQueryNormalizer.cs`): runs `QueryOptimizer.Optimize` then `PhysicalJoinReorderRules.Apply`. Both mutate the `Select` in place (see [joins.md](joins.md), [access-paths.md](access-paths.md)).
3. `TryCompileCaseBucketCount`.
4. Gate: `CanCompileSimpleTableProjection`. If false, tier 1 gives up with a `rejectionReason`.
5. `SelectPlanningPipeline.Plan` (`Core/SelectPlanningPipeline.cs`): `Binder.BindSelect` -> `LogicalOptimizer.Optimize` -> `LogicalPhysicalPlanBuilder.Build`. A `SatsaviException` here rejects tier 1.
6. Aggregate matchers in `AggregatePlanner` (grouped, count(*), table aggregate, filtered aggregate). See [aggregation.md](aggregation.md).
7. `TryMatchSimpleProjectionAccess` on the physical tree, then a `switch` over `AccessKind` that calls `TableAccessEmitter` or `IndexAccessEmitter`. See [access-paths.md](access-paths.md).

### Tier 2: `PhysicalSelectCompiler.EmitSelect`
File: `CodeGeneration/PhysicalSelectCompiler.cs`. Order:
1. `SelectNormalizer.NormalizeForCompilation` again (on the same, already-normalised `Select` when tier 1 rejected).
2. `SelectPlanBuilder.Build` (`Core/SelectPlanBuilder.cs`): clone, `JoinOrderPlanner.Plan`/`ApplyBestOrder`, single-table `AccessPathPlanner.Plan`, `BuildJoinStrategies`, relational and physical trees, `PlanCostEstimator.Estimate`, `PlanInvariantValidator.Validate`. The executed `Select` is the planner's clone (`plannedForExecution`).
3. `PlanInvariantValidator.Validate` a second time.
4. `TryBuildLogicalExecutionAccessPath`: re-runs the tier-1 pipeline and keeps its single-table access path only if it agrees with `AccessPathPlanner` (`SameExecutionAccessPath`).
5. Recursive-CTE counter fast paths (`TryCompileRecursiveCounterMax/Sum/Projection`).
6. Source setup: `PreparePhysicalSources`, `MaterializePhysicalCtes`, `MaterializePhysicalSources`. See [sources-and-ctes.md](sources-and-ctes.md).
7. `AnalyzePhysicalResultShape` then `TryCompilePhysicalFastPath` (count(*), table aggregates, three-bucket CASE count, five window fast paths, indexed count GROUP BY).
8. `TryCompilePhysicalWindowSelect` (general window path). See [windows.md](windows.md).
9. Non-aggregate: no-FROM select, indexed OR union, order planning, DISTINCT index shortcut, ordered index shortcut, rowid equality/range, index equality/range/IS NULL, IN multi-point, LIKE prefix; otherwise the generic nested join loop. See [code-generation.md](code-generation.md).
10. Aggregate: `CompilePhysicalAggregateSelect`.

## Fast-path philosophy

- The code is a chain of `Try*` methods. Each checks a narrow AST shape, and if it matches it emits a complete program (including `Init`, `Transaction`, `ResultRow`, `Halt` and column names) and returns `true`. Callers return immediately.
- There is no cost comparison between fast paths. Order in the chain decides which one runs. Changing the order changes plans.
- Shape checks are structural and are repeated per emitter, so the same predicate rules (literal kinds, `Lit_Int` LIMIT, no `WithTies`, no DISTINCT) are re-implemented in many places.
- Both tiers write the same marker, `Noop` with P4 `"physical-plan compiler"` (`PhysicalPlanCompiler.Marker`, `PhysicalSelectCompiler.CompilerMarker`). `EXPLAIN` output therefore cannot tell which tier or emitter compiled a query; tier-1 programs use fixed cursor numbers 0 (table), 1 (index), 2 (sorter).
- Because each fast path re-derives semantics (NULL handling, collation, ordering, LIMIT/OFFSET), it can diverge from the general path. Confirmed divergences are listed under known issues in each sub-doc.

## Statistics and cardinality inputs

| Input | Where produced | Consumed by |
|---|---|---|
| `TableInfo.Statistics.RowCount` | `SatsaviConnection.RefreshTableStatistics` (full b-tree count during `ANALYZE`), or loaded from `satsavi_stat1` | `JoinOrderPlanner.EstimateTableRows`, `PlanCostEstimator.EstimateTableRows` |
| `IndexInfo.Statistics` (`RowCount`, `DistinctPrefixCounts`) | `DatabaseSchema.RefreshStatistics` (from in-memory index entries) or `satsavi_stat1` | `AccessPathPlanner.ScoreIndexPlanWithStatistics`, `JoinOrderPlanner.TryEstimateProbeRows`, `PlanCostEstimator.EstimateIndexSeek` |
| Defaults | `JoinOrderPlanner.DefaultRows` and `PlanCostEstimator.DefaultTableRows` = 10,000 | when no statistics exist |

- `ANALYZE` runs `VdbeExecutor.ExecuteAnalyze` (`Execution/Operations/VdbeExecutor.MaintenanceOps.cs`): refresh index stats, refresh table stats, `PersistStatistics`, then clear both plan caches.
- `PersistStatistics` (`Api/Connection/SatsaviConnection.SchemaCoordination.cs`) rewrites `satsavi_stat1(id, stat_key, row_count, distinct_counts)`; keys are `table:<name>` and `index:<name>`, `distinct_counts` is a comma list. `LoadPersistedStatistics` reads it on open and after a foreign schema-cookie change.
- `DatabaseSchema.StatisticsVersion` is bumped by `RefreshStatistics` and `MarkStatisticsLoaded`; it is part of the plan cache key.
- `PhysicalPlanNode.EstimatedRows/EstimatedCost` (filled by `PlanCostEstimator`) are only read for `EXPLAIN QUERY PLAN` text. They do not drive any decision.
- Without `ANALYZE`, `AccessPathPlanner` uses fixed scores and `JoinOrderPlanner` assumes one row per index probe.

## Plan caching boundary

Owned by the Api area (`Api/Connection/SatsaviConnection.Preparation.cs`, `Infrastructure/Caching/QueryPlanCache.cs`); described here only where it touches planning.
- `Prepare` uses the cache only when `EnableQueryPlanCache`, no trigger pseudo-rows, and the SQL does not start with INSERT/UPDATE/DELETE/REPLACE.
- Key (`BuildPlanCacheKey`): sorted table names, `stats=<StatisticsVersion>`, `like=<CaseSensitiveLike>`, normalised SQL. SELECT literals stay in the key (only INSERT literal extraction parameterises), so literal-dependent planning decisions (literal LIMIT, IN lists, LIKE prefixes) are safe to cache.
- What is cached is the compiled `Vdbe` (cloned with `CloneTemplate` on hit), not the plan tree.
- Invalidation: DDL (`SatsaviCommand`, `planAffecting`), `ANALYZE`, foreign schema-cookie change (`ClearQueryPlanCache` in `SchemaCoordination`), and the `SatsaviResourceLimits` callback (constructed with `ClearQueryPlanCache` in `SatsaviConnection.Lifecycle.cs`). Index creation does not change the table-name part of the key; correctness relies on the DDL clear.
- Runtime subqueries and CTE bodies compiled through `SubQueryEval` go through `SatsaviConnection.GetOrPrepareSubquery`, which bypasses the plan cache (they are reused per executor frame via `VdbeExecutor.GetOrPrepareStatement`).
- `GlobalConfig.Instance.QueryPlanCache` is cleared on DDL/ANALYZE but `Prepare` never reads it. Unverified: it appears unused for lookups.

## Process-wide state in scope

| State | Holds | Notes |
|---|---|---|
| `LiteralExprComparer.Instance` (`Sorting/PhysicalSelectCompiler.OrderAccessPlanning.cs`) | stateless comparer | immutable, safe |
| `WindowDictionaryPool` (`Compiler/Select/WindowDictionaryPool.cs`, used by `AnalyzePhysicalResultShape`) | up to 128 pooled `Dictionary<string, WindowSpec>` | static `ObjectPool`; `Reset` clears on return; rented and returned inside one call, so no data crosses statements |

No other static mutable fields, `[ThreadStatic]` or caches exist under `Compiler/Planning`. Planner inputs that are shared and mutable are schema objects (`TableInfo.Statistics`, `IndexInfo.Statistics`, `IndexInfo.Entries`), owned by the connection's `DatabaseSchema`.

## Sub-documents

| Doc | Covers |
|---|---|
| [core-models.md](core-models.md) | `SelectPlanBuilder`, plan node models, `PlanCostEstimator`, `PlanInvariantValidator`, `SelectPlanningPipeline` |
| [access-paths.md](access-paths.md) | `QueryOptimizer` rewrites, `AccessPathPlanner`, `WhereTerm`/`QueryPlan`, rowid/index/covering emitters |
| [code-generation.md](code-generation.md) | tier dispatch, fast-path chain, generic loop, DISTINCT, LIMIT/OFFSET, EXPLAIN |
| [joins.md](joins.md) | reorder rules, `JoinOrderPlanner`, join strategies, hash/index/rowid joins, outer joins |
| [aggregation.md](aggregation.md) | tier-1 aggregate emitters, streaming/hash GROUP BY, count fast paths |
| [sorting.md](sorting.md) | sorter setup, top-K, index-provided order |
| [sources-and-ctes.md](sources-and-ctes.md) | VALUES, TVF, subqueries in FROM, CTE materialisation, recursive CTEs |
| [windows.md](windows.md) | general window path and streaming window fast paths |

## Tests

- `tests/SatsaviDB.Tests/Compiler/`: `PhysicalPlanCompilerTests.cs` (tier-1 shapes; asserts the shared marker), `SelectPipelineTests.cs`, `CompilerPipelineBoundaryTests.cs`, `PlanInvariantValidatorTests.cs`, `QueryOptimizationTests.cs`, `LogicalPlanBuilderTests.cs`, `CompilerConsistencyTests.cs`.
- `tests/SatsaviDB.Tests/Sql/`: `SqliteDifferentialTests.cs` and `SqliteSemanticDifferentialTests.cs` (compare against Microsoft.Data.Sqlite), `JoinTests.cs`, `WindowTests.cs`, `SubqueryTests.cs`, `LimitPushdownTests.cs`, `WithTiesTests.cs`, `CompoundSelectTests.cs`, `CoreGapProbeTests.cs`, `AnalyzeCommandTests.cs`.
- `tests/SatsaviDB.Tests/Execution/`: `QueryPlanCacheTests.cs`, `HashJoinTests.cs`, `SorterAndWindowTests.cs`.
- `tests/SatsaviDB.Tests/Performance/`: `ConfirmedPerformanceRegressionTests.cs`, `ApiAllocationBaselineTests.cs`, `SorterAndPatternPerformanceTests.cs`.

## How to change it

- Prefer adding a SQLite differential case (`SqliteSemanticDifferentialTests`) before touching any emitter; every shape below has at least one confirmed divergence.
- To add a fast path, see [code-generation.md](code-generation.md#how-to-change-it).
- If you change `Select` rewrite rules, remember they run twice on the same object when tier 1 rejects (`TryCompile` then `EmitSelect`); keep them idempotent.

## Known issues (summary)

Each is detailed with evidence in the sub-doc named. All were reproduced against the Release build with a scratch program.
1. `GROUP BY a, b` with `SELECT a` is rewritten to `SELECT DISTINCT a` and loses rows ([access-paths.md](access-paths.md)).
2. Upper-bound-only index ranges (`n < 20`) return NULL rows ([access-paths.md](access-paths.md)).
3. `count(*) ... WHERE n = NULL` with an index on `n` counts NULL rows ([aggregation.md](aggregation.md)).
4. Tier 1 drops `ORDER BY` for IN-list and LIKE-prefix index scans ([sorting.md](sorting.md)).
5. IN-list index scans return duplicates for repeated values ([access-paths.md](access-paths.md)).
6. Partial indexes are used for full-table ordering, DISTINCT and streaming GROUP BY ([sorting.md](sorting.md), [aggregation.md](aggregation.md)).
7. Index seeks and index order ignore column collation ([access-paths.md](access-paths.md)).
8. RIGHT JOIN rewriting breaks `SELECT *` and multi-table chains ([joins.md](joins.md)).
9. Window functions: only the first window spec is used, and unordered frames compute running values ([windows.md](windows.md)).
10. `SELECT DISTINCT ... OFFSET n` applies OFFSET before de-duplication ([code-generation.md](code-generation.md)).
11. With `case_sensitive_like` on, `LIKE 'ab%'` is rewritten to `>= 'ab' AND < 'ab~'` and loses rows ([access-paths.md](access-paths.md)).
12. Hash joins treat `1` and `1.0` as different keys ([joins.md](joins.md)).
13. Recursive-CTE counter fast paths ignore LIMIT and overflow silently; a FROM alias equal to a CTE name is bound to the CTE ([sources-and-ctes.md](sources-and-ctes.md)).
14. Dead code: `QueryJoinPlanner`, `HashJoinBuilder`, `ExternalSorter`, `TryCompileSimpleNestedLoopJoin`, `ClauseOptimizer.IsSimpleCountStar/CanUseTopKHeap` ([joins.md](joins.md), [sorting.md](sorting.md)).
