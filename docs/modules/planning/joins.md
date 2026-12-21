# Joins: ordering and strategies

**Purpose.** Rewrites the FROM list (RIGHT JOIN normalisation, heuristic and cost-based inner-join reordering), labels each join with a strategy (rowid lookup, indexed probe, hash, nested loop), and emits the probe/build code inside the tier-2 generic loop.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Joins/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Run from `SelectNormalizer.NormalizeForCompilation` (`PhysicalJoinReorderRules.Apply`), `SelectPlanBuilder.Build` (`JoinOrderPlanner`, `ChooseJoinKind`), `PhysicalSelectCompiler.EmitSelect` and the aggregate join paths. Runtime hash tables are in `Execution/Joins` (`HashJoinSpec`, `VdbeExecutor.HashJoinOps.cs`).

## Key types

| Type | File | Role |
|---|---|---|
| `PhysicalJoinReorderRules` | `PhysicalJoinReorderRules.cs` | Heuristic rewrites run during normalisation |
| `JoinOrderPlanner` | `JoinOrderPlanner.cs` | Cost-based inner-join permutation (bitmask DP), run by `SelectPlanBuilder` |
| `PhysicalJoinAnalysis`, `AnalyzePhysicalJoins` | `PhysicalSelectCompiler.JoinPlanning.cs` | Per-inner-cursor arrays: ON condition, LEFT/FULL matched register, rowid probe, index probe, hash key |
| `PlanPhysicalOuterAccess`, `EmitPhysicalOuterAccessStart/CurrentRow` | `PhysicalSelectCompiler.JoinPlanning.cs` | How the outermost table is read |
| `JoinPredicatePlacement` | `JoinPredicatePlacement.cs` | Moves WHERE conditions into the ON clause of the last table they read |
| `TryPlanHashJoin`, `EmitHashJoinBuild`, `EmitInnerScanStart` | `PhysicalSelectCompiler.InnerAccessPlanning.cs` | Lookup tables and rowid ranges for inner tables |
| `TryGetIndexJoinProbe`, `TryGetHashJoinKey`, `RowidPayloadCacheMode` | `PhysicalSelectCompiler.JoinProbePlanning.cs` | Probe extraction and `NotExists` payload-cache flags |
| `EmitPhysicalDirectJoinLoopTail`, `EmitPhysicalOrderedJoinLoopTail` | `PhysicalSelectCompiler.JoinTailCompilation.cs` | Loop closing, LEFT JOIN null rows |

## Flow

### 1. Normalisation rules (`PhysicalJoinReorderRules.Apply`, in order)
1. `OuterJoinNormalization.Apply`: `a RIGHT JOIN b ON c` becomes `b LEFT JOIN a ON c`. Items before a RIGHT or FULL JOIN that is not the first join move into a derived table first (`MoveIntoDerivedTable`): every column of those items that the statement references is projected as `__joinedN_cK` through `SourceColumnLifter` (`Compiler/Select/SourceColumnLifter.cs`, shared with `SplitWindowSpecs`), also when the reference sits in a correlated subquery (`CorrelatedReferences`). Result aliases win over columns in ORDER BY.
2. `TryReorderSelectiveInnerJoinGraph`: 3 to 6 plain tables, all simple inner joins, no `*`, and the query has ORDER BY, GROUP BY or aggregates. Picks a driver by `ScoreSelectiveJoinDriver` (local WHERE terms: `=` 100, IN 90, IS NULL 80, LIKE prefix 70, range 60) and attaches tables that can be probed.
3. `TryReorderTwoTableSelectiveInnerJoin`: two plain tables; if only the right one has a local selective WHERE term and the left can be probed from the join, swap them.
4. `TryReorderTwoTableAggregateJoin` / `TryReorderThreeTableAggregateJoin`: dimension/fact shapes where GROUP BY keys come from the dimension and aggregates read the fact; drive from the fact if it has an unfiltered index on the join column.

### 2. Cost-based order (`JoinOrderPlanner.Plan`, `ApplyBestOrder`)
- Eligible only if (`CanReorder`): 2 to 8 FROM items; no `*`; no GROUP BY, HAVING or aggregate in the select list; all plain base tables; first item has no join clause; others are inner joins with ON (no USING, LEFT, CROSS, NATURAL); distinct aliases; every ON references at least two tables; the join graph is connected (`IsConnected`).
- Inputs: base rows (`TableInfo.Statistics.RowCount` or 10,000), filtered rows (`EstimateLocalFilteredRows`: `=` on an integer PK -> 1, other `=` /100, IS NULL /100, IN and LIKE prefix /20, range /4, else /2), probe fan-out (`TryEstimateProbeRows`: integer PK -> 1; first prefix of an unpartial index -> `AverageRowsPerPrefix` or 1 without stats).
- Search: DP over subsets (`SearchBestOrder`) where each table must attach through a probe-able predicate (`AttachRequirement.AnyProbe`). Extending cost = `rows * (log2(baseRows) + rowsPerProbe)` when probed, else `rows * filteredRows`.
- The best order is used only if it is cheaper than the identity order (costed with `AnyJoin`). `ApplyBestOrder` re-plans, then rebuilds `From` assigning each ON predicate to the first position where all its tables are placed (`FindAttachPredicate`).

### 2b. Conditions in WHERE (`JoinPredicatePlacement.Apply`)
After the order is final, a WHERE comparison, IN list, BETWEEN, IS NULL or LIKE that names a column of an inner-joined
item moves into that item's ON clause when the item is the last one it reads, so `FROM a, b WHERE a.x = b.x` is planned
like `a JOIN b ON a.x = b.x`. Nothing moves when the FROM list has a RIGHT or FULL JOIN, into a LEFT JOIN item, into
FTS5, R-tree or table-function items, or when the condition has a subquery or function call.

### 3. Strategy labels (`SelectPlanBuilder.ChooseJoinKind`)
RowidLookupJoin > IndexedJoin > HashJoin > NestedLoopJoin, decided from the first `=` conjunct that names an inner column. See [core-models.md](core-models.md).

### 4. Emission (`AnalyzePhysicalJoins`, `EmitInnerJoinLoopHeads`, `EmitInnerJoinLoopTails`)
- `AnalyzePhysicalJoins` (and `AnalyzePhysicalAggregateJoinState` for aggregates) picks, per inner FROM item, a rowid probe, an index probe, a hash key or a plain scan. LEFT and FULL items get a matched register (`MatchedRegs`).
- `PhysicalSelectCompiler.JoinLoopEmission.cs` emits the inner loops for all three consumers (plain projection and sorter in `EmitSelect`, `EmitGroupedAggregateRowQualification`, `EmitNoGroupAggregatePredicates`). For each item `i`, in FROM order, one block: reset matched/null-mode registers, TVF open, R-tree filter, open and position the cursor, check the rest of the ON clause (failure jumps to `next_i`), set matched, then the continue label `cont_i`. Every probe key is compiled after all earlier items are positioned, so a key may reference any earlier item.
  - `RowidLookupJoin`: `TryGetRowidJoinProbe` finds one `=` conjunct between the inner IPK/rowid and an outer-only expression; `MustBeInt` + `NotExists`, no loop. The other conjuncts are checked afterwards (`RowidProbeResidual`); the opcode-level aggregate fast paths are used only when there are none.
  - `IndexedJoin`: `TryGetIndexJoinProbe` (skips partial indexes) builds a key; NULL key parts skip the item (`=` never matches NULL); `SeekGE` + `IdxGT`, then either a covered-column cache or `IdxRowid` + `NotExists`; the residual ON is checked.
  - Hash table (`HashJoinPlan`): the key is an `=` conjunct whose inner side is a column. Without one, a constant key is used when the conditions on the inner table alone keep few rows (`KeepsFewRows`: IN, BETWEEN, IS NULL, LIKE, `=`, or a lower and an upper bound). Only inner rows that pass those conditions enter the table. It is built at the first probe (`BuiltReg`), so an outer side without rows reads nothing; the full ON is re-checked. When the key and filter read only the inner table (`DependsOnlyOnInnerRows`), `EmitHashJoinBuild` gives `BuildHashTable` a result register and the `HashBuildReusable` flag and skips the build loop when the executor installed a retained table: a correlated subquery then builds it once, not per outer row ([../execution/joins-and-windows.md](../execution/joins-and-windows.md#retained-build-tables-correlated-subqueries)).
  - Otherwise a scan with the ON as a filter. Bounds on the inner rowid that read only earlier items limit the scan (`FindRowidBounds`: `SeekGE`/`SeekGT` and a stop test).
- "Earlier" is decided by position in `CompileContext.Tables`, not by cursor number: CTE cursors are allocated after table cursors.
- The caller emits the body (WHERE, result row, sorter insert or aggregate step) once, then `EmitInnerJoinLoopTails` closes the loops innermost first. At the end of a LEFT/FULL item that matched nothing it runs `NullRow`, sets the null-mode register and jumps back to `cont_i`, so the NULL-extended row flows through the later items, the WHERE clause and the body like any other row; `next_i` leaves the item when null mode is set. This is SQLite's `iLeftJoin` scheme.
- Column caches are keyed by `(cursor, column)` from `ResolveColumnFull`, which returns `(0, 0, null)` for a name it cannot resolve; `TryCopyCachedColumn` therefore refuses a null column, so `u.rowid` (no real `rowid` column) is read with `Rowid` instead of copying the cached first column of cursor 0 (it returned the outer key on LEFT JOIN NULL rows). FTS5 match terms (`f MATCH 'q'`, `f = 'q'`, `FtsMatchTarget.IsMatchTerm`) are never hash-join keys (`TryGetHashJoinKey`).
- Column caches: a LEFT/FULL item compiles its block with a copy of the column-register dictionary and never caches its own columns (index-covered caches, `IndexProbeRowidOnly`, `NotExistsExistsOnly` are disabled), because the jump to `cont_i` skips the code that would fill them.
- FULL JOIN unmatched right rows come from `EmitPhysicalFullOuterUnmatchedRows` after the loops. That code sees no WHERE, later joins, grouping, ORDER BY or LIMIT, so `OuterJoinNormalization` leaves a FULL JOIN in place only in a SELECT that just projects it; otherwise the pair becomes a derived table (`__joinedN`) and the rest of the SELECT reads that. The optimizer must not push predicates back into it (`DerivedTableMerge.HasRightOrFullJoin`), or the rewrite repeats without end.
- Outer-key streaming GROUP BY (`IsOuterKeyStreamingGroupBy`) emits a group only when the body ran for that outer row (`StreamingGroupRowsReg`), so an inner join or a WHERE that removes every joined row produces no group.

## Invariants

- Without ANALYZE statistics, `JoinOrderPlanner` estimates an index probe at one row per key prefix
  (the historical assumption): table size alone cannot establish fanout.

- Reordering is applied only to inner joins of plain tables; outer joins keep source order (both `CanReorder` and every reorder rule check `JoinType`).
- `JoinOrderPlan.OriginalIndexes` is a permutation; `PlanInvariantValidator` checks it and that observed physical join kinds equal `JoinStrategies`.
- `ApplyBestOrder` must succeed whenever `Plan` says `Reordered`; `SelectPlanBuilder.Build` throws otherwise.

## Process-wide state

None in this folder. Hash tables are rented at runtime from `HashTablePool` (Execution area).

## Tests

`Sql/RightJoinRewriteTests.cs` (RIGHT JOIN after other joins, LEFT JOIN with FTS MATCH or rowid terms in ON), `Sql/PlannerJoinDifferentialTests.cs` (join chains, LEFT JOIN followed by joins, aggregates over joins, `t.*`, with and without indexes), `Sql/JoinAccessDifferentialTests.cs` (ranges, conditions on the inner table, WHERE placement), `Sql/JoinTests.cs`, `Execution/HashJoinTests.cs`, `Sql/CoreGapProbeTests.cs` (JoinOrderPlanner), `Sql/FeatureProbeTests.cs` (RIGHT JOIN), `Compiler/PlanInvariantValidatorTests.cs`, `Sql/SqliteDifferentialTests.cs`.

## How to change it

- New heuristic reorder: add a method to `PhysicalJoinReorderRules.Apply`. It runs before `JoinOrderPlanner`, so the cost-based planner sees your output as the identity order. Copy items with `CloneFromItem` (it does not copy `FuncName`/`FuncArgs`; only use it for plain tables).
- New strategy: add a `PhysicalPlanKind`, choose it in `ChooseJoinKind`, choose it in `AnalyzePhysicalJoins`/`AnalyzePhysicalAggregateJoinState` and realise it in `EmitInnerJoinLoopHead`/`EmitInnerJoinLoopTails` (shared by every consumer). Update `PlanInvariantValidator`.
- Test with LEFT JOIN null rows, NULL join keys, duplicate keys, mixed integer/real keys, and `SELECT *` column order.

## Known issues and risks

All reproduced with the Release build unless marked.
- **Hash join keys.** `HashJoinTable.HashMem` hashes an integral REAL like the equal integer, so `1` and `1.0` meet. An equality whose comparison affinity would convert a key (`TEXT` column = `INTEGER` column) is not used as a hash key (`HashKeyNeedsNoConversion`), so the join falls back to a probe or a nested loop with the ON check. An index probe is used only when the index column serves the comparison affinity (`ExprCompiler.IndexColumnServesComparison`) and its key is converted (`IndexJoinProbe.KeyAffinities`, `CompileIndexProbeKey`). Equalities whose comparison collation is not BINARY are never used as hash keys or index probes.
- **Plan label vs execution.** `IndexedJoin` labelled for a partial index runs as a nested loop ([core-models.md](core-models.md)).
- **Unqualified columns in `JoinOrderPlanner`.** `TryGetInnerColumn` requires `expr.TableName == innerAlias`, so ON clauses with unqualified columns are never probe-able and block reordering (performance only).
- A filtered subquery that no equality connects to another table is not merged into the join
  (`DerivedTableMerge.IsJoinedByEquality`): its filter would run for every pair of rows.
- `OptimizeInSubqueries` turns `x IN (SELECT key ...)` and `EXISTS` into a join only when the key can match one row
  under the comparison used (rowid, or a unique column with the same affinity and BINARY collation on both sides), after
  `ColumnReferenceQualifier` has qualified every name; `*` is limited to the outer table first.
