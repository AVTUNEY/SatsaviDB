# Logical plan

**Purpose.** Builds a small relational operator tree from a `BoundSelect`,
applies two rewrite rules (predicate pushdown and projection pruning), and
maps the result to a `PhysicalPlanNode` tree with access-path choices
(rowid seek/range, index seek/range/multi-point/LIKE-prefix, ordered index
scan, hash vs nested-loop join, streaming vs hash aggregate). The physical
tree is then consumed by Planning's code emitters.

**Folder / namespace.** `src/SatsaviDB/Compiler/Logical/`
(`LogicalPlan.cs`, `LogicalOptimizer.cs`, `LogicalPredicatePushdown.cs`,
`LogicalPhysicalPlanBuilder.cs`), namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Consumes binding types (`BoundSelect`,
`BoundExpression`, `BoundColumn`) and schema (`IndexInfo`,
`IndexStatistics`). Produces Planning types (`PhysicalPlanNode`,
`PhysicalPlanKind`, `QueryPlan`, `WhereTerm`, `PlanCostEstimator`,
`ExplainPlanRow`). Called from `SelectPlanningPipeline` (Planning).

## Invariants

- Logical tree shape (`LogicalPlanBuilder.Build`):
  `Project -> [Limit] -> [Sort] -> [Distinct] -> [Aggregate] -> [Filter] -> FROM`,
  where FROM is a left-deep chain of `Join(left, Scan)` in FROM order. The
  root is always `Project` (`LogicalPlanValidator.ValidateNode`).
- Child counts are fixed per kind (Scan 0, Join 2, others 1); Filter has a
  predicate; Sort has keys; Limit has limit or offset; Aggregate has keys,
  calls or HAVING; `Properties.OutputSchema.Count == OutputColumns.Count`;
  unique-key columns are in the output (`LogicalPlanValidator`).
- Every rule runs between two `LogicalPlanValidator.Validate` calls
  (`LogicalOptimizer.ApplyRule`), and the physical tree is validated by
  `LogicalPhysicalPlanValidator.Validate` (root must be Project).
- Rules build new nodes instead of mutating input nodes
  (`LogicalPredicatePushdown.Push*`, `LogicalProjectionPruner.Prune*`).
- Predicate pushdown splits WHERE on AND and pushes a conjunct to one side
  of a join only when the join is inner-like (`None`, `Inner`, `Cross`;
  `LogicalPredicatePushdown.IsInnerJoin`) and the conjunct references at
  least one column, all from that side. Outer-join WHERE stays above the
  join.
- Failures throw `SatsaviException` ("logical plan invariant failure",
  "logical physical planning failure"), which the caller treats as
  "fall back to legacy codegen".

## Key types

| Type | File | Role |
|---|---|---|
| `LogicalPlanNode`, `LogicalPlanKind`, `LogicalPlan` | `LogicalPlan.cs` | Operator tree (Scan, Filter, Project, Join, Sort, Limit, Aggregate, Distinct) |
| `LogicalPlanProperties`, `LogicalOrdering`, `LogicalUniqueKey` | `LogicalPlan.cs` | Output schema, referenced columns, orderings, unique keys |
| `LogicalPlanBuilder` | `LogicalPlan.cs` | `BoundSelect` -> `LogicalPlan` |
| `LogicalPlanValidator` | `LogicalPlan.cs` | Structural checks |
| `LogicalProjectionPruner` | `LogicalPlan.cs` | Narrows scan/join output columns to what is referenced |
| `LogicalPredicatePushdown` | `LogicalPredicatePushdown.cs` | Moves WHERE conjuncts below inner joins |
| `LogicalOptimizer`, `LogicalOptimizationResult`, `LogicalOptimizationStep` | `LogicalOptimizer.cs` | Runs rules, records fingerprints for EXPLAIN |
| `LogicalPhysicalPlanBuilder` | `LogicalPhysicalPlanBuilder.cs` | Logical -> physical mapping, access paths, `Explain` rows |
| `LogicalPhysicalPlanValidator` | `LogicalPhysicalPlanBuilder.cs` | Physical tree checks |

## Flow

`LogicalOptimizer.OptimizeWithTrace` -> "predicate pushdown" ->
"projection pruning"; each step stores before/after fingerprints
(`Fingerprint`: node kinds, output column ids, predicate name, projection
count). `LogicalPhysicalPlanBuilder.Build` then walks the tree:

- `BuildFilter` over a `Scan` tries `TryBuildRowidAccessPath`, then
  `TryBuildIndexAccessPath` (candidates from `schema.IndexesForTable`,
  ranked by `CompareIndexCandidates` using `EstimateIndexCandidateRows`,
  which uses `IndexStatistics.AverageRowsPerPrefix` when ANALYZE data
  exists, else fixed guesses).
- `BuildSort` over a `Scan` tries `TryBuildOrderingIndexScan`; otherwise it
  drops the sort if `OrderingSatisfies` the child's provided ordering.
- `BuildAggregate` tries `TryBuildGroupingOrderedAccessPath`; strategy is
  Scalar (no GROUP BY), Streaming (input ordered on group keys) or Hash.
- `BuildJoin` picks `HashJoin` for inner-like joins with an equality between
  the two sides (`ContainsEqualityBetween`), else `NestedLoopJoin`.
- `PlanCostEstimator.Estimate` (Planning) annotates rows/cost when a schema
  is supplied.
- `Explain(LogicalPhysicalPlanningResult)` emits the rows shown by
  `EXPLAIN QUERY PLAN` for selects that take this path: "LOGICAL
  OPTIMIZATION" (rules, changed/unchanged), "LOGICAL PLAN", "PHYSICAL PLAN".

## Process-wide state

None. All classes are static and stateless, or per-plan instances.

## Tests

`tests/SatsaviDB.Tests/Compiler/LogicalPlanBuilderTests.cs`,
`PlanInvariantValidatorTests.cs`, `SelectPipelineTests.cs`,
`CompilerPipelineBoundaryTests.cs` (trace contents),
`QueryOptimizationTests.cs`; result-level coverage in
`tests/SatsaviDB.Tests/Sql/QueryTests.cs`, `JoinTests.cs`,
`LimitPushdownTests.cs`.

## How to change it

- New rule: write a `Func<LogicalPlan, LogicalPlan>` that rebuilds nodes and
  recomputes properties (follow `LogicalPredicatePushdown.Recompute*`), add
  it to `LogicalOptimizer.OptimizeWithTrace` via `ApplyRule`, add a
  `LogicalPlanBuilderTests` case asserting the fingerprint change, and a
  result test.
- New access path: add a `Try*` method in `LogicalPhysicalPlanBuilder`,
  make it respect partial-index predicates, expression-index columns, index
  sort direction and collation (none of the current ones do; see below),
  and add an `EXPLAIN QUERY PLAN` assertion plus a SQLite differential
  result test.

## Known issues and risks

- Partial indexes are used as if complete. `TryBuildIndexAccessPath`,
  `TryBuildOrderingIndexScan` and `TryBuildGroupingOrderedAccessPath` never
  read `IndexInfo.WhereExpr` (no reference in `Compiler/Logical/`; the
  Planning access-path code does check it). Observed with
  `CREATE INDEX ixpart ON t(a) WHERE a > 2` on rows a = 1,2,2,3:
  `SELECT a FROM t ORDER BY a` returns only `3`, `WHERE a = 1` returns no
  rows, `SELECT count(*) FROM t WHERE a < 3` returns 0.
- Expression indexes are treated as indexes on column 0. These methods
  compare `IndexInfo.ColumnIndexes` only, and
  `DdlCompiler.CompileCreateIndex` stores `0` for expression columns.
  Observed with `CREATE INDEX ixlow ON t(lower(b))` and rows
  (1,'z'),(2,'a'),(3,'m'): `ORDER BY a` returns 2,3,1; `WHERE a = 1` returns
  nothing; `WHERE a > 1 ORDER BY a` returns 1,2,3.
- `IndexOrderingSatisfies` and `OrderingSatisfies` ignore `NullsLast`,
  `IndexInfo.Descending` and collation; `IndexOrderingSatisfies` rejects
  any DESC key. Unverified whether this produces wrong order in practice.
- Pushdown does not check determinism; Unverified: pushing a predicate with
  `random()` below a join changes how often it is evaluated.
- `TryBuildGroupingOrderedAccessPath` passes `caseSensitiveLike: false`
  regardless of the connection setting.
