# Core plan models

**Purpose.** Defines the plan objects that tier 2 builds before emitting code (`SelectPlan`, `RelationalPlanNode`, `PhysicalPlanNode`), the builder that produces them, a cost annotator for EXPLAIN, and a validator that rejects malformed plans. Also holds `SelectPlanningPipeline`, the entry used by tier 1 and EXPLAIN.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Core/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Uses `JoinOrderPlanner` ([joins.md](joins.md)), `AccessPathPlanner` ([access-paths.md](access-paths.md)), `Binder`, `LogicalOptimizer`, `LogicalPhysicalPlanBuilder` (Compiler/Logical). Used by `PhysicalSelectCompiler.EmitSelect`, `PhysicalPlanCompiler.TryCompile`, `PhysicalSelectCompiler.CompileExplain`.

## Key types

| Type | File | Role |
|---|---|---|
| `SelectPlanningPipeline` | `SelectPlanningPipeline.cs` | `Plan`/`PlanWithTrace`: bind, logical optimise, build physical tree, in that order. Used by tier 1, `TryBuildLogicalExecutionAccessPath`, and EXPLAIN QUERY PLAN. Code generation consumes the result but is deliberately not part of the pipeline |
| `SelectPlanBuilder` | `SelectPlanBuilder.cs` | Tier-2 planner: clone, join order, access path, join strategies, trees, costs, validation |
| `SelectPlan` | `RelationalPlan.cs` | Result: `Logical`, `Physical`, `SingleTableAccessPath`, `JoinStrategies`, `JoinOrder` |
| `RelationalPlanNode` / `RelationalPlanKind` | `RelationalPlan.cs` | Logical tree (Scan, Values, TVF, Subquery, Filter, Project, Join, Aggregate, Sort, Limit, Distinct, Compound) |
| `PhysicalPlanNode` / `PhysicalPlanKind` | `RelationalPlan.cs` | Physical tree; carries `AccessPath` (`QueryPlan`), `Table`, `Predicate`, `AggregateStrategy`, `Properties`, estimates |
| `PhysicalPlanProperties` | `RelationalPlan.cs` | `ProvidedOrdering`, `CoveredColumns`, `EqualityColumns`, `ReadsFromIndex`; filled by `LogicalPhysicalPlanBuilder`, read by tier 1 |
| `JoinOrderPlan` | `RelationalPlan.cs` | Chosen permutation, cost, `Reordered`, reason |
| `PlanCostEstimator` | `PlanCostEstimator.cs` | Bottom-up rows/cost estimates for EXPLAIN text only |
| `PlanInvariantValidator` | `PlanInvariantValidator.cs` | Throws `SatsaviException("planner invariant ...")` on malformed plans |
| `PhysicalCompileSession` | `PhysicalCompileSession.cs` | Tier-1 helper: holds `VdbeBuilder` + schema, creates `CompileContext`, emits `OpenRead`/`OpenIndex` |

## Flow: `SelectPlanBuilder.Build`

1. `CloneSelectForPlanning`: shallow clone of `Select` with a new `From` list of shallow-cloned `FromItem`s. Expressions, columns and ORDER BY lists are shared with the input.
2. `JoinOrderPlanner.Plan`; if `Reordered`, `JoinOrderPlanner.ApplyBestOrder` rewrites the clone's `From` (throws if it cannot).
3. `TryBuildSingleTableAccessPath`: only when `CanPushSingleTableWhere` (one base table, WHERE present). Calls `AccessPathPlanner.Plan` with `CollectWhereTerms(where)`.
4. `BuildJoinStrategies`: element 0 is `TableScan`; element i is `ChooseJoinKind(From[i])`:
   - no `JoinOn` -> `NestedLoopJoin` (note: `JoinUsing` alone is not considered);
   - an `=` conjunct on an inner column that is an integer primary key of a rowid table -> `RowidLookupJoin`;
   - an `=` conjunct on an inner column that is the first column of any index (partial indexes included) -> `IndexedJoin`;
   - any `=` conjunct -> `HashJoin`; otherwise `NestedLoopJoin`.
5. `BuildLogical` and `BuildPhysical`: fixed operator stack Project <- Limit <- Sort <- Distinct <- Aggregate <- Filter <- From. Aggregate strategy is `Scalar` without GROUP BY, else `Hash`; `Streaming` is never assigned here.
6. `PlanCostEstimator.Estimate`, then `PlanInvariantValidator.Validate`.

`SelectPlanBuilder.Explain` renders the physical tree as `ExplainPlanRow`s with `(rows=.., cost=..)` suffixes; used only when the logical planner cannot explain the query.

## Invariants (enforced by `PlanInvariantValidator`)

- Multi-table queries have a `JoinOrderPlan` that is a permutation of `0..n-1`; `Reordered` implies a non-identity order (`ValidateJoinOrder`).
- `JoinStrategies.Count == max(1, From.Count)`; `RowidLookupJoin`, `IndexedJoin`, `HashJoin` need an ON/USING condition; `HashJoin` and `IndexedJoin` need an `=` somewhere in it (`ContainsJoinPredicate` searches all sub-expressions, so `a = b OR c` passes) (`ValidateJoinStrategies`).
- A single base-table SELECT has an access path iff it has a WHERE (`ValidateSingleTableAccessPath`).
- Node arity: scans 0 children, unary operators 1, joins 2; `Compound` is not checked. Only `Aggregate` nodes may carry an aggregate strategy, and they must (`ValidatePhysicalNodeKinds`).
- For non-compound selects, join kinds found walking the left spine match `JoinStrategies` (`ValidatePhysicalPlan`).

The validator runs twice per tier-2 compile (inside `SelectPlanBuilder.Build` and again in `EmitSelect`). It only checks plan structure, never emitted bytecode.

## Cost model (`PlanCostEstimator`)

| Node | Rows | Cost |
|---|---|---|
| TableScan | table rows (stats or 10,000) | rows |
| RowidSeek | 1 | 1 |
| RowidRangeScan / IndexRangeScan / LikePrefix | rows x 0.25 / 0.10 / 0.05 | log2(rows) + rows |
| IndexSeek | `AverageRowsPerPrefix(prefix)` or rows/100 | log2 + rows |
| Filter | child / 2 | child cost + child rows |
| Joins | `min(left, right)` | per-kind formulas |

`ValuesScan` rows are parsed from the first number in the node's `Detail` string (`ExtractFirstNumber`). Estimates feed only EXPLAIN output.

## Process-wide state

None. All types are static classes without fields or per-call objects.

## Tests

`tests/SatsaviDB.Tests/Compiler/PlanInvariantValidatorTests.cs`, `CompilerPipelineBoundaryTests.cs`, `LogicalPlanBuilderTests.cs`, `Sql/CoreGapProbeTests.cs` (uses `SelectPlanBuilder` and `JoinOrderPlanner`).

## How to change it

- New physical node kind: add to `PhysicalPlanKind`, handle it in `SelectPlanBuilder.CreateScanNode` or `BuildPhysical`, in `PlanCostEstimator.EstimateNode`, in `PlanInvariantValidator.ValidatePhysicalNodeKinds` (arity) and `CollectOuterJoinKinds`, and in tier-1 `TryMatchAccessNode` if tier 1 should handle it. Add a case to `PlanInvariantValidatorTests`.
- New join strategy: `ChooseJoinKind` decides it, but tier 2 only honours it if `AnalyzePhysicalJoins` ([joins.md](joins.md)) has matching code.

## Known issues and risks

- Two physical planners exist: `SelectPlanBuilder` (tier 2) and `LogicalPhysicalPlanBuilder` (tier 1, EXPLAIN). They choose access paths with different code (`AccessPathPlanner` vs `LogicalPhysicalPlanBuilder.TryBuildIndexPrefixPlan`). `TryBuildLogicalExecutionAccessPath` papers over this by discarding the logical choice when it differs, and re-runs the whole bind/optimise/plan pipeline per tier-2 compile.
- `TryBuildLogicalExecutionAccessPath` calls `SelectPlanningPipeline.Plan(sel, schema)` without `caseSensitiveLike`, so LIKE-prefix plans compare across different LIKE modes (`PhysicalSelectCompiler.LogicalExecutionAccessPath.cs`).
- EXPLAIN QUERY PLAN (`CompileExplain` -> `EmitRelationalExplainQueryPlan`) plans the un-normalised `Select` (no `QueryOptimizer`, no reorder rules) and never consults the fast-path chain, so it can describe a plan that is not the one executed.
- `ChooseJoinKind` labels a join `IndexedJoin` even when the only matching index is partial, and ignores `JoinUsing`-only joins (`SelectPlanBuilder.ChooseJoinKind`). Tier 2's `TryGetIndexJoinProbe` skips partial indexes, so such a join silently runs as a nested loop while the plan (and EXPLAIN) says `INDEXED JOIN`.
- `CloneSelectForPlanning` shares expression trees with the input; any planner step that mutates an `Expr` would leak into the caller's AST.
