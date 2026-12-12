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

1. `InlineSingleUseCtes`: a non-recursive CTE referenced exactly once in the top-level FROM, and nowhere else (subqueries, JOIN ON, other FROM subqueries; `ReferencedOutsideTopLevelFrom`), becomes a derived table.
2. `ExpandViewReferences`.
3. `FlattenSimpleDerivedTables` (derived table without DISTINCT/GROUP BY/ORDER BY/LIMIT/CTEs, aggregates or window functions; `CanFlattenSimpleDerivedTable`). Declined when the outer SELECT has one FROM item and reads an unqualified column the derived table does not expose (`ReadsUnmappedColumns`): that column belongs to an outer query and would be captured by the inner table. With several FROM items `DerivedTableMerge.TryQualify` qualifies every reference and declines the merge when the derived table is the null-extended side of an outer join or its columns contain subqueries. It is also declined when an unqualified column has the name of a column of the inner table, because the reference may mean another FROM item. An outer `*` or `alias.*` over the derived table is replaced by the derived table's own result columns (`ExpandStarToDerivedColumns`); when that is not possible (several FROM items, or derived columns that are stars or duplicate names) the derived table is not flattened (`SelectsAllColumnsOf`). `CollapseSingleDerivedWrappers` never collapses a wrapper whose columns include a star.
4. `PushPredicatesIntoDerivedSubqueries`: not into a derived table that computes windows, nor below an aggregate without GROUP BY unless the predicate becomes HAVING.
5. `CollapseSingleDerivedWrappers`: merges `SELECT cols FROM (sub)` into `sub`. Declined when the wrapper aggregates or uses windows and `sub` reshapes rows (DISTINCT, GROUP BY, HAVING, LIMIT/OFFSET, aggregates, windows; `AggregatesOrWindows`, `ReshapesRows`), because `count(*)` would then count the base rows, when a LIMIT/OFFSET would move onto an aggregate that returns one row, when a windowed wrapper reads a join, or has ORDER BY (SQLite's flattening rule 16), because `group_concat` and other order-sensitive aggregates see the subquery's order. Also declined when `sub` computes window functions and the wrapper has ORDER BY or computes expressions (`SubqueryComputesWindows`, `ProjectsPlainColumns`): the merged SELECT would need windows in ORDER BY or mixed with plain columns, which the window path cannot run (see [windows.md](windows.md)).
6. `FlattenNonCorrelatedSubqueries` -> `OptimizeWhereExpr`: strips DISTINCT from `IN (SELECT DISTINCT ...)` without LIMIT. LIKE is never rewritten into a range (the old `'pre~'` upper bound lost rows and numbers); LIKE-prefix index plans are built by the planners, only for columns with TEXT affinity (`QueryPlanningHelpers.HasTextAffinity`), with `IncrementString` upper bounds under `case_sensitive_like` and ASCII case variants otherwise.
7. `HoistScalarSubqueries`: renames uncorrelated scalar subqueries in WHERE to `_hoisted_scalar_N`.
8. `OptimizeInSubqueries`: single-table outer query; rewrites one `IN (SELECT unique_col ...)` or `EXISTS` on a unique column into an extra FROM item.
9. `PushGroupKeyHavingToWhere`: single plain table; HAVING built only from group-key columns, literals and simple operators moves to WHERE.
10. `NormalizeGroupByWithoutAggregates`: GROUP BY without aggregates, HAVING, windows, compound, whose result columns are exactly the group keys (same set of `ExprToSql` texts in both directions) -> `Distinct = true`, `GroupBy = null`. If a group key is not projected (`SELECT a ... GROUP BY a, b`) the GROUP BY is kept, because DISTINCT would merge groups.
11. `ReorderPredicates`: `ClauseOptimizer.ReorderAndPredicates` sorts AND conjuncts by `EstimatePredicateCost`.

Most steps mutate the passed `Select` (for example `PushGroupKeyHavingToWhere` assigns `select.Where`/`select.Having`).

## Flow: `AccessPathPlanner.Plan` (tier 2)

1. If the table has a column where `IsIntegerPrimaryKey` (`PrimaryKey` and type starts with `INT`): first `=` term on it -> `RowidEquality`; else first lower and first upper bound -> `RowidRange`. This wins unconditionally over any index.
2. Otherwise, for each index on the table (skipping partial indexes unless `IndexUsability.IsPartialPredicateImplied`): build a composite prefix plan (`TryBuildCompositeIndexPlan`) and a single-column plan (`TryBuildSingleColumnIndexPlan`). Single-column priority: `=` > `IN` (all literal/param values) > `IS NULL` > range > LIKE prefix. Expression indexes match terms by lower-cased `ExprSql`.
3. Score: without statistics a fixed table (`ScoreIndexPlan`: equality 1000 minus 100 per prefix column, multi-point 1200, IS NULL 1400, range 2000, LIKE 2200). With statistics, `ScoreIndexPlanWithStatistics` estimates rows from `AverageRowsPerPrefix`, literal range sampling over `IndexInfo.Entries` (`TryEstimateLiteralRangeRows`, only when `StorageCurrent`), plus type and residual penalties. Lowest score wins.
4. Terms consumed by the path go to `UsedTerms`; other extracted terms stay in `RemainingTerms`. Conjuncts that are not `WhereTerm`s (OR, arithmetic, subqueries) are not in either list; `MarkUntrackedResidualIfNeeded` (`PhysicalSelectCompiler.PlanningUtilities.cs`) adds a synthetic remaining term so emitters know a residual exists.
5. Emitters re-derive the residual with `RemovePlannedAccessTerms` (tier 2) or `BuildResidualPredicate` (tier 1): every top-level conjunct that textually matches a used term is dropped; the rest is evaluated per row.

Tier 1 does not use `AccessPathPlanner`; its access path comes from `LogicalPhysicalPlanBuilder` (Compiler/Logical). Tier 1 may then swap to a covering index (`CoveringIndexPlanner.TryFindProjectionReplacementAccessPath` / `TryFindAggregateReplacementAccessPath`).

## Invariants

- `QueryOptimizer.ReorderPredicates` reorders AND predicates by estimated cost
  (`ClauseOptimizer.ReorderAndPredicates`) so cheap terms short-circuit first.

- Partial indexes (SQLite rule, conservative syntactic form): an index with a `WhereExpr` may be used only
  when `IndexUsability.IsPartialPredicateImplied` holds. Every AND conjunct of the index predicate must equal a
  `WhereTerm` of the query (same column, operator and literal value; `IN` lists and `BETWEEN` compared term by
  term; bound parameters, function terms, LIKE and any explicit `COLLATE` never match), or be `col IS NOT NULL`
  with a query term on `col` that rejects NULL (`=`, `<`, `<=`, `>`, `>=`, `IN`, LIKE prefix). Paths with no
  WHERE (full ordered scans, DISTINCT skip-scan, unfiltered streaming GROUP BY, the `IN`/`EXISTS` uniqueness
  proof in `QueryOptimizer.IsUniqueSingleColumn`) use only `IsFullColumnIndex` indexes.
- Collation (ADR-0023): `IndexInfo.KeyCollations[i]` is the key column's collation (explicit `COLLATE` in the index, else the declared one). `IndexInfo.TryAddIndexedColumn` stores a column as a plain column only when that collation equals the table column's declared collation and is BINARY or the file uses the collated key order (format 7); otherwise it is an expression column (`ColumnExprs[i]` = the collated column reference) that no planner uses. So a plain column's index order always matches comparisons and ORDER BY on that column without an explicit `COLLATE`. On the query side any explicit `COLLATE` (BINARY included) on an operand disables index use: such comparisons are not `WhereTerm`s (`HasCollatedOperand`), tier 1 ignores collated operands and ORDER BY keys (`IsColumn`, `IsComparableLiteral`, `IsBinaryOrderColumn`), and tier-2 order helpers require `IsBinaryColumnReference` (no collation). Audited paths that use collated plain columns: `AccessPathPlanner` (equality, range, IS NULL, IN with collation-aware de-duplication; no LIKE prefix and no collated expression columns), tier-1 `TryBuildIndexPrefixPlan`/`TryBuildOrderingIndexScan` (multi-point scans do not claim index order on a collated column), tier-2 ORDER BY (`TryOrderLiteralInValuesForIndexOrder` declines collated columns) and the DISTINCT skip-scan (collations must match per column). Every other planner path skips indexes with `IndexInfo.HasCollatedKeyColumns` (joins, IN/EXISTS probes, grouping, covering, windows, compounds, foreign keys).
- Exact numeric keys: with the legacy order, literals of magnitude 2^53 or more are not index keys (`IsInexactIndexKey`). For indexes in collated order they are: tier 2 passes `QueryPlanningHelpers.CollectExactKeyTerms(where)` to `AccessPathPlanner.Plan` (used only for `UsesCollatedOrder` indexes, never for rowid paths; `SelectQueryPlan(..., where)`), tier 1 builds index terms with `exactKeys`. `LiteralExprComparer` and IN de-duplication compare integers with reals exactly.
- Expression index columns store `ColumnIndexes[i] = -1` and `Columns[i] = ""`, so column-based matchers never
  pick them; tier 1 skips any index with an expression column. Only `AccessPathPlanner` uses them, matching
  `ExprSql` text.

- Literals are compared in the column's affinity before any planner sees them: `ComparisonLiteralAffinity.Apply`
  runs at the end of `SelectNormalizer.NormalizeForCompilation` (and on UPDATE/DELETE WHERE) and rewrites, in WHERE,
  HAVING and ON, every literal compared with a column of a base table in scope (comparisons, BETWEEN, IN lists):
  TEXT columns get the literal as text (`1` -> `'1'`), numeric columns get whole numeric text as a number
  (`'12'` -> `12`). Parameters are annotated instead (`Expr.ComparisonAffinity`, except for INTEGER PRIMARY KEY
  columns, whose seeks convert keys themselves). Unresolvable or ambiguous columns (derived tables, views, CTEs,
  TVFs) are left alone; their runtime comparison still applies affinity. Index keys therefore compare in the same
  domain as the SQL comparison, so the seek and the residual agree.
- Rowid seeks follow SQLite for keys that are not integers: `NotExists`/`SeekRowid`/`Found` treat a key that is
  not an integer after numeric affinity as not found (`TryRowidKey`); rowid `SeekGE`/`SeekGT`/`SeekLE`/`SeekLT`
  round REAL bounds, give no rows for NULL and for text below, and all rows for text above
  (`TryRowidLowerBound`, `TryRowidUpperBound`). `MustBeInt` applies NUMERIC affinity first.
- Used terms are assumed to be fully enforced by the seek/stop opcodes, so they are not re-checked (`RemovePlannedAccessTerms`, `EmitResidualPredicate`). Any mismatch between index comparison and SQL comparison (NULL, affinity, collation) therefore returns wrong rows.
- Range emitters do not skip NULL index keys or check NULL bound values, so the planners only mark a range bound as used (enforced by the index, dropped from the residual) when it cannot let such rows through: a lower bound is used only if its value is a non-NULL literal (`QueryPlanningHelpers.IsNonNullLiteral`); an upper bound only if it is a non-NULL literal and a lower bound exists, because NULL keys sort first and an upper-bound-only scan starts at them. Other bounds still position the scan but stay in `RemainingTerms`, so the WHERE re-checks every row (`AccessPathPlanner.AddEnforcedRangeTerms`, `LogicalPhysicalPlanBuilder.TryBuildIndexPrefixPlan`). A comparison with a NULL literal (`n = NULL`, `n > NULL`) is never a `WhereTerm` (`TryExtractColTerm`, tier-1 `IsComparableLiteral`).
- IN-list values are normalised once at plan time by `QueryPlanningHelpers.TryBuildDistinctInValues` (both planners): NULL literals are dropped, literals equal as index keys (`12`, `12.0`) are kept once, and a list with a bound parameter is only used when it has a single value (parameters cannot be de-duplicated at compile time). Every multi-point emitter loops over the values once, so duplicates returned rows twice. Tier 1 also sorts literal values (`LiteralExprComparer`), which is what lets it report index order for a multi-point scan.
- Every index key, including composite prefixes, range bounds and stop keys, is checked with `IsNull key -> exit` (`EmitExitOnNullKey`, tier-1 equivalents) before it is used: a comparison with NULL matches nothing.
- Range scans take their start and stop from `IndexScanBounds.Of`, which swaps the lower and upper bound when the range column is `DESC`. Seek and stop keys are always the whole equality prefix plus the bound.
- `IS NULL` on an index column seeks to `(prefix..., NULL)` (`EmitIsNullSeek`, `EmitIndexEqualityPosition`). Starting at the first entry is right only for a leading ascending column (`IndexScanBounds.StartsWithNulls`).
- A path that answers a query from the index alone (`TryCompileIndexedFilteredCountStar`, the streaming GROUP BY index plan) must call `MarkUntrackedConjuncts` before testing `RemainingTerms.Count == 0`; otherwise EXISTS, bare columns and arithmetic in WHERE are silently dropped.
- `DatabaseSchema.IndexesForTable` returns nothing for a `TableInfo.IsTransient` table (CTE, derived table, VALUES, TVF), so a source named like a catalog table never uses that table's indexes.
- `IsIntegerPrimaryKey` is the rowid-alias test everywhere in planning; it does not check `WithoutRowid` (only `ChooseJoinKind` and `TryGetRowidJoinProbe` do).
- Every conjunct of WHERE is either used by the access path or evaluated per row. `CollectWhereTerms` only understands
  comparisons, IN, IS NULL and LIKE, so any other conjunct (`v`, `NOT v`, a function, EXISTS) is recorded as a marker in
  `QueryPlan.RemainingTerms` (`MarkUntrackedConjuncts`, `MarkUntrackedResidualIfNeeded`). A path that treats an empty
  `RemainingTerms` as "no filter left" depends on it (`Sql/ConditionTruthDifferentialTests.cs`).
- `TryCompilePhysicalRowidRange` emits rows directly and is only used without a pending ORDER BY.
- When columns come from a covering index the table cursor is not positioned: expressions must be compiled through
  `CompileWithColumnCache`, which publishes the cached registers in `CompileContext.CachedColumns` for nested nodes.

## Process-wide state

None.

## Tests

`Compiler/PhysicalPlanCompilerTests.cs` (rowid seek, index seek, covering cases), `Compiler/QueryOptimizationTests.cs` (rewrites, ANALYZE-driven choice), `Sql/QueryTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Performance/ConfirmedPerformanceRegressionTests.cs`.

## How to change it

- New sargable operator: extend `QueryPlanningHelpers.TryExtractColTerm`, both `AccessPathPlanner.TryBuildSingleColumnIndexPlan` and `LogicalPhysicalPlanBuilder` (tier 1), `ExprMatchesWhereTerm` (so the conjunct is dropped from the residual only when enforced), and every emitter that switches on `QueryPlan.PlanType` (search `PlanType.` in `Planning/`). Add NULL, affinity and collation cases to `SqliteSemanticDifferentialTests`.
- New rewrite in `QueryOptimizer`: keep it idempotent (it can run twice on one `Select`) and add an equivalence test that runs the query with and without the triggering shape.

## Known issues and risks

- **Collation.** Comparisons, IN lists, IN (SELECT), DISTINCT, GROUP BY and collated aggregates follow column and explicit collations ([expressions.md](../compiler/expressions.md), [aggregation.md](aggregation.md)). Collated indexes serve only files at format 7 (ADR-0023); in older files NOCASE/RTRIM indexes are maintained but unused and UNIQUE NOCASE/RTRIM is enforced in BINARY order until the first upgrade. An index whose collation differs from the column's declared one (`b COLLATE NOCASE` on a BINARY column) is never used, even where SQLite would use it for `b = 'x' COLLATE NOCASE`.

All reproduced with the Release build unless marked.

- **`DetectLikePrefix` treats `\` as an escape** although LIKE has no default escape (not changed).
- **`ExprSideMatchesWhereTerm` treats `rowid` as column `id`.** A `rowid = v` conjunct is considered enforced by any used term on a column named `id` with the same value text (`PhysicalSelectCompiler.PredicatePlanning.cs`). Unverified whether a reachable query loses that residual.
- **`IsIntegerPrimaryKey` accepts `INT PRIMARY KEY`.** SQLite treats only `INTEGER PRIMARY KEY` as a rowid alias. Probing `CREATE TABLE ip(id INT PRIMARY KEY, v)` showed rowid equal to `id`, so storage is consistent with the planner here; the divergence is from SQLite, not internal.
- **Rowid paths win unconditionally.** `id > 5 AND email = 'x'` takes `RowidRange` even when a unique index on `email` exists (`AccessPathPlanner.Plan`). Performance only.
- **`OptimizeInSubqueries` and self-joins.** `TryRewriteUniqueInSubqueryToJoin` / `TryRewriteUniqueExistsSubqueryToJoin` decline when the subquery's table name or alias is already used in the outer FROM: `WHERE id IN (SELECT id FROM t WHERE id > 3)` over `t` returned the cross product.
