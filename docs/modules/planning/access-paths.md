# Access paths and query rewrites

**Purpose.** Decides how a single table is read (full scan, rowid seek/range, index seek/range/IS NULL, IN multi-point, LIKE-prefix ranges, covering index) and emits the bytecode for it. Also holds `QueryOptimizer`, the AST rewrite pass that runs before any planning.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/AccessPaths/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Uses `DatabaseSchema.IndexesForTable`, `IndexInfo` (`Columns`, `ColumnExprs`, `Descending`, `WhereExpr`, `Statistics`, `Entries`), `ExprCompiler`. Used by both tiers ([code-generation.md](code-generation.md)), aggregation and join planning.

## Key types

| Type | File | Role |
|---|---|---|
| `QueryOptimizer` | `QueryOptimizer.cs` | Ordered AST rewrites, run by `SelectNormalizer.NormalizeForCompilation` |
| `ClauseOptimizer` | `ClauseOptimizer.cs` | LIKE-prefix detection/rewrite, AND-predicate reordering by estimated cost |
| `WhereTerm` | `SqlCompilerQueryPlanning.cs` | One sargable conjunct: `ColName`, `TableAlias`, `Op` (`=`,`<`,`<=`,`>`,`>=`,`IN`,`IS NULL`,`LIKE_PREFIX`), `ValueExpr`, `ExprSql` for function terms |
| `QueryPlan` | `SqlCompilerQueryPlanning.cs` | Chosen access path: `Type`, `IndexName`, bounds, `IndexPrefixTerms`, `InValues`, `LikePrefixes`, `UsedTerms`, `RemainingTerms` |
| `QueryPlanningHelpers` | `SqlCompilerQueryPlanning.cs` | `CollectWhereTerms`, `IsIntegerPrimaryKey`, `TryGetRowidJoinProbe`, `ExprRefsOnlyOuterCursors` |
| `AccessPathPlanner` | `AccessPathPlanner.cs` | Tier-2 single-table chooser (`Plan`) |
| `IndexUsability` | `IndexUsability.cs` | Which indexes a path may use: `IsFullColumnIndex`, `HasExpressionColumns`, `IsPartialPredicateImplied` |
| `TableAccessEmitter`, `IndexAccessEmitter` | `PhysicalPlanCompiler.TableAccess.cs`, `.IndexAccess.cs` | Tier-1 projection emitters per `AccessKind` |
| `CoveringIndexPlanner`, `CoveringIndexAnalyzer`, `CoveringIndexOpener`, `CoveredResidualEmitter` | `PhysicalPlanCompiler.Covering*.cs`, `.CoveredResidualEmitter.cs` | Tier-1 covering-index substitution and index-only residual checks |
| `PhysicalSelectCompiler` access partials | `PhysicalSelectCompiler.IndexCompilation.cs`, `.RowidCompilation.cs`, `.CoveredIndexCompilation.cs`, `.AccessPlanning.cs`, `.PredicatePlanning.cs`, `.IndexedGroupCompilation.cs` | Tier-2 emitters and outer-table access for joins |

## QueryOptimizer rewrite order (`QueryOptimizer.Optimize`)

1. `InlineSingleUseCtes`: a non-recursive CTE referenced exactly once in the top-level FROM becomes a derived table. Only top-level FROM items are counted.
2. `ExpandViewReferences`.
3. `FlattenSimpleDerivedTables` (derived table without DISTINCT/GROUP BY/ORDER BY/LIMIT/CTEs/windows; `CanFlattenSimpleDerivedTable`).
4. `PushPredicatesIntoDerivedSubqueries`.
5. `FlattenAggregateDerivedJoins`.
6. `CollapseSingleDerivedWrappers`.
7. `FlattenNonCorrelatedSubqueries` -> `OptimizeWhereExpr`: strips DISTINCT from `IN (SELECT DISTINCT ...)` without LIMIT; when `caseSensitiveLike`, rewrites `col LIKE 'pre%'` to `col >= 'pre' AND col < 'pre~'` (`OptimizeLikeExpr`, `ClauseOptimizer.ConvertLikePrefixToRange`).
8. `HoistScalarSubqueries`: renames uncorrelated scalar subqueries in WHERE to `_hoisted_scalar_N`.
9. `OptimizeInSubqueries`: single-table outer query; rewrites one `IN (SELECT unique_col ...)` or `EXISTS` on a unique column into an extra FROM item.
10. `PushGroupKeyHavingToWhere`: single plain table; HAVING built only from group-key columns, literals and simple operators moves to WHERE.
11. `NormalizeGroupByWithoutAggregates`: GROUP BY without aggregates, HAVING, windows, compound -> `Distinct = true`, `GroupBy = null`.
12. `ReorderPredicates`: `ClauseOptimizer.ReorderAndPredicates` sorts AND conjuncts by `EstimatePredicateCost`.

Most steps mutate the passed `Select` (for example `PushGroupKeyHavingToWhere` assigns `select.Where`/`select.Having`).

## Flow: `AccessPathPlanner.Plan` (tier 2)

1. If the table has a column where `IsIntegerPrimaryKey` (`PrimaryKey` and type starts with `INT`): first `=` term on it -> `RowidEquality`; else first lower and first upper bound -> `RowidRange`. This wins unconditionally over any index.
2. Otherwise, for each index on the table (skipping partial indexes unless `IndexUsability.IsPartialPredicateImplied`): build a composite prefix plan (`TryBuildCompositeIndexPlan`) and a single-column plan (`TryBuildSingleColumnIndexPlan`). Single-column priority: `=` > `IN` (all literal/param values) > `IS NULL` > range > LIKE prefix. Expression indexes match terms by lower-cased `ExprSql`.
3. Score: without statistics a fixed table (`ScoreIndexPlan`: equality 1000 minus 100 per prefix column, multi-point 1200, IS NULL 1400, range 2000, LIKE 2200). With statistics, `ScoreIndexPlanWithStatistics` estimates rows from `AverageRowsPerPrefix`, literal range sampling over `IndexInfo.Entries` (`TryEstimateLiteralRangeRows`, only when `StorageCurrent`), plus type and residual penalties. Lowest score wins.
4. Terms consumed by the path go to `UsedTerms`; other extracted terms stay in `RemainingTerms`. Conjuncts that are not `WhereTerm`s (OR, arithmetic, subqueries) are not in either list; `MarkUntrackedResidualIfNeeded` (`PhysicalSelectCompiler.PlanningUtilities.cs`) adds a synthetic remaining term so emitters know a residual exists.
5. Emitters re-derive the residual with `RemovePlannedAccessTerms` (tier 2) or `BuildResidualPredicate` (tier 1): every top-level conjunct that textually matches a used term is dropped; the rest is evaluated per row.

Tier 1 does not use `AccessPathPlanner`; its access path comes from `LogicalPhysicalPlanBuilder` (Compiler/Logical). Tier 1 may then swap to a covering index (`CoveringIndexPlanner.TryFindProjectionReplacementAccessPath` / `TryFindAggregateReplacementAccessPath`).

## Invariants

- Partial indexes (SQLite rule, conservative syntactic form): an index with a `WhereExpr` may be used only
  when `IndexUsability.IsPartialPredicateImplied` holds. Every AND conjunct of the index predicate must equal a
  `WhereTerm` of the query (same column, operator and literal value; `IN` lists and `BETWEEN` compared term by
  term; bound parameters, function terms, LIKE and any explicit `COLLATE` never match), or be `col IS NOT NULL`
  with a query term on `col` that rejects NULL (`=`, `<`, `<=`, `>`, `>=`, `IN`, LIKE prefix). Paths with no
  WHERE (full ordered scans, DISTINCT skip-scan, unfiltered streaming GROUP BY, the `IN`/`EXISTS` uniqueness
  proof in `QueryOptimizer.IsUniqueSingleColumn`) use only `IsFullColumnIndex` indexes.
- Expression index columns store `ColumnIndexes[i] = -1` and `Columns[i] = ""`, so column-based matchers never
  pick them; tier 1 skips any index with an expression column. Only `AccessPathPlanner` uses them, matching
  `ExprSql` text.

- Used terms are assumed to be fully enforced by the seek/stop opcodes, so they are not re-checked (`RemovePlannedAccessTerms`, `EmitResidualPredicate`). Any mismatch between index comparison and SQL comparison (NULL, affinity, collation) therefore returns wrong rows.
- NULL keys are skipped only by some emitters: tier-2 equality seeks and both multi-point projection emitters emit `IsNull keyReg -> skip` before `SeekGE` (`PhysicalSelectCompiler.IndexCompilation.cs`, `IndexAccessEmitter.EmitIndexMultiPointProjection`). `FilteredAggregateEmitter.TryEmitIndexedCountStar` (equality) and `FilteredAggregateEmitter.EmitIndexMultiPoint` do not, and no range emitter checks bounds or skips NULL entries.
- `IsIntegerPrimaryKey` is the rowid-alias test everywhere in planning; it does not check `WithoutRowid` (only `ChooseJoinKind` and `TryGetRowidJoinProbe` do).

## Process-wide state

None.

## Tests

`Compiler/PhysicalPlanCompilerTests.cs` (rowid seek, index seek, covering cases), `Compiler/QueryOptimizationTests.cs` (rewrites, ANALYZE-driven choice), `Sql/QueryTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Sql/AnalyzeCommandTests.cs`, `Performance/ConfirmedPerformanceRegressionTests.cs`.

## How to change it

- New sargable operator: extend `QueryPlanningHelpers.TryExtractColTerm`, both `AccessPathPlanner.TryBuildSingleColumnIndexPlan` and `LogicalPhysicalPlanBuilder` (tier 1), `ExprMatchesWhereTerm` (so the conjunct is dropped from the residual only when enforced), and every emitter that switches on `QueryPlan.PlanType` (search `PlanType.` in `Planning/`). Add NULL, affinity and collation cases to `SqliteSemanticDifferentialTests`.
- New rewrite in `QueryOptimizer`: keep it idempotent (it can run twice on one `Select`) and add an equivalence test that runs the query with and without the triggering shape.

## Known issues and risks

All reproduced with the Release build unless marked.

- **GROUP BY to DISTINCT drops rows.** `NormalizeGroupByWithoutAggregates` only checks that each output column is a group key, not that each group key is output. `SELECT a FROM g GROUP BY a, b` on rows (1,1),(1,2),(2,1) returns `1, 2`; SQLite returns `1, 1, 2`.
- **Upper-bound-only index ranges return NULLs.** With an index on `n` and two NULL rows, `SELECT id FROM t WHERE n <= 13` returns ids 4,5 (NULL) as well as 1,2; `count(*) WHERE n < 20` returns 4 instead of 2. Range emitters start with `Rewind`/`SeekGE` from the index start and never skip NULL keys (`PhysicalPlanCompiler.EmitIndexRangePosition`, `PhysicalSelectCompiler.TryCompilePhysicalIndexAccess`, `FilteredAggregateEmitter.TryEmitIndexedCountStar`). Bound values are also not NULL-checked.
- **IN-list duplicates.** `WHERE n IN (12, 12, 13)` with an index returns row 1 twice; `IN (12.0, 12)` likewise. `IndexAccessEmitter.EmitIndexMultiPointProjection`, `PhysicalSelectCompiler.TryCompilePhysicalIndexMultiPoint` and `FilteredAggregateEmitter.EmitIndexMultiPoint` loop over `InValues` with no de-duplication; `count(*) ... IN (12,12,13)` returns 3. `OpenPhysicalOuterInValueCursor` (joins) and `PlanGroupedAggregateOuterAccess` insert each value into an ephemeral table under a new rowid, so they keep duplicates too (not reproduced).
- **Collation ignored by index seeks.** Column `name TEXT COLLATE NOCASE` with rows 'Abc','abc': `WHERE name = 'abc'` returns 2 rows by scan, 1 row after `CREATE INDEX ... (name)`. Neither `AccessPathPlanner` nor `IndexInfo` models collation.
- **LIKE rewrite under `case_sensitive_like`.** `OptimizeLikeExpr` turns `LIKE 'ab%'` into `>= 'ab' AND < 'ab~'`. With the pragma on, rows 'ab~x' and 'abé' are lost, and `n LIKE '12%'` on an INTEGER column returns nothing (SQLite matches 123, 124). `DetectLikePrefix` also treats `\` as an escape although LIKE has no default escape.
- **`ExprSideMatchesWhereTerm` treats `rowid` as column `id`.** A `rowid = v` conjunct is considered enforced by any used term on a column named `id` with the same value text (`PhysicalSelectCompiler.PredicatePlanning.cs`). Unverified whether a reachable query loses that residual.
- **`IsIntegerPrimaryKey` accepts `INT PRIMARY KEY`.** SQLite treats only `INTEGER PRIMARY KEY` as a rowid alias. Probing `CREATE TABLE ip(id INT PRIMARY KEY, v)` showed rowid equal to `id`, so storage is consistent with the planner here; the divergence is from SQLite, not internal.
- **Rowid paths win unconditionally.** `id > 5 AND email = 'x'` takes `RowidRange` even when a unique index on `email` exists (`AccessPathPlanner.Plan`). Performance only.
- **Inlined CTE still referenced in a subquery.** `WITH x AS (...) SELECT a FROM x WHERE a IN (SELECT a FROM x)` fails with "no such table: x": `InlineSingleUseCtes` counts only top-level FROM references, then sets `select.Ctes = null`.
