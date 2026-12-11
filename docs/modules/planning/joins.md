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
| `TryGetIndexJoinProbe`, `TryGetHashJoinKey`, `RowidPayloadCacheMode` | `PhysicalSelectCompiler.JoinProbePlanning.cs` | Probe extraction and `NotExists` payload-cache flags |
| `EmitPhysicalDirectJoinLoopTail`, `EmitPhysicalOrderedJoinLoopTail` | `PhysicalSelectCompiler.JoinTailCompilation.cs` | Loop closing, LEFT JOIN null rows |
| `QueryJoinPlanner`, `HashJoinBuilder` | `QueryJoinPlanner.cs`, `HashJoinBuilder.cs` | Not used by the compiler (see known issues) |
| `TryCompileSimpleNestedLoopJoin` | `PhysicalPlanCompiler.Join.cs` | Tier-1 join emitter with no callers |

## Flow

### 1. Normalisation rules (`PhysicalJoinReorderRules.Apply`, in order)
1. `NormalizeRightJoins`: for each item with `JoinType.Right`, swap it with the previous FROM item and turn it into a LEFT JOIN carrying the RIGHT JOIN's ON/USING.
2. `TryReorderSelectiveInnerJoinGraph`: 3 to 6 plain tables, all simple inner joins, no `*`, and the query has ORDER BY, GROUP BY or aggregates. Picks a driver by `ScoreSelectiveJoinDriver` (local WHERE terms: `=` 100, IN 90, IS NULL 80, LIKE prefix 70, range 60) and attaches tables that can be probed.
3. `TryReorderTwoTableSelectiveInnerJoin`: two plain tables; if only the right one has a local selective WHERE term and the left can be probed from the join, swap them.
4. `TryReorderTwoTableAggregateJoin` / `TryReorderThreeTableAggregateJoin`: dimension/fact shapes where GROUP BY keys come from the dimension and aggregates read the fact; drive from the fact if it has an unfiltered index on the join column.

### 2. Cost-based order (`JoinOrderPlanner.Plan`, `ApplyBestOrder`)
- Eligible only if (`CanReorder`): 2 to 8 FROM items; no `*`; no GROUP BY, HAVING or aggregate in the select list; all plain base tables; first item has no join clause; others are inner joins with ON (no USING, LEFT, CROSS, NATURAL); distinct aliases; every ON references at least two tables; the join graph is connected (`IsConnected`).
- Inputs: base rows (`TableInfo.Statistics.RowCount` or 10,000), filtered rows (`EstimateLocalFilteredRows`: `=` on an integer PK -> 1, other `=` /100, IS NULL /100, IN and LIKE prefix /20, range /4, else /2), probe fan-out (`TryEstimateProbeRows`: integer PK -> 1; first prefix of an unpartial index -> `AverageRowsPerPrefix` or 1 without stats).
- Search: DP over subsets (`SearchBestOrder`) where each table must attach through a probe-able predicate (`AttachRequirement.AnyProbe`). Extending cost = `rows * (log2(baseRows) + rowsPerProbe)` when probed, else `rows * filteredRows`.
- The best order is used only if it is cheaper than the identity order (costed with `AnyJoin`). `ApplyBestOrder` re-plans, then rebuilds `From` assigning each ON predicate to the first position where all its tables are placed (`FindAttachPredicate`).

### 3. Strategy labels (`SelectPlanBuilder.ChooseJoinKind`)
RowidLookupJoin > IndexedJoin > HashJoin > NestedLoopJoin, decided from the first `=` conjunct that names an inner column. See [core-models.md](core-models.md).

### 4. Emission (`AnalyzePhysicalJoins`, `EmitSelect`)
- LEFT and FULL items get a matched register (`MatchedRegs`) used for null-row emission.
- `RowidLookupJoin`: `TryGetRowidJoinProbe` requires the whole ON to be a single `=` between the inner IPK/rowid and an outer-only expression; emits `MustBeInt` + `NotExists`.
- `IndexedJoin`: `TryGetIndexJoinProbe` (skips partial indexes) builds a key; the probe is deferred until after earlier predicates when it references another index-probed cursor. Emits `SeekGE` + `IdxGT`, then either a covered-column cache or `IdxRowid` + `NotExists`. Residual ON terms are compiled separately.
- `HashJoin`: `EmitPhysicalHashJoinBuilds` emits `BuildHashTable`, scans the inner table once with `AddRowToHashTable`; the probe uses `ProbeHashTable` and loops over matching rowids.
- If a labelled strategy cannot be realised (no usable probe/key) the inner table is scanned with `Rewind` and the ON condition is a plain filter.
- FULL JOIN unmatched right rows come from `EmitPhysicalFullOuterUnmatchedRows`.

## Invariants

- Reordering is applied only to inner joins of plain tables; outer joins keep source order (both `CanReorder` and every reorder rule check `JoinType`).
- `JoinOrderPlan.OriginalIndexes` is a permutation; `PlanInvariantValidator` checks it and that observed physical join kinds equal `JoinStrategies`.
- `ApplyBestOrder` must succeed whenever `Plan` says `Reordered`; `SelectPlanBuilder.Build` throws otherwise.

## Process-wide state

None in this folder. Hash tables are rented at runtime from `HashTablePool` (Execution area).

## Tests

`Sql/JoinTests.cs`, `Execution/HashJoinTests.cs` (also unit-tests the unused `HashJoinBuilder`), `Sql/CoreGapProbeTests.cs` (JoinOrderPlanner), `Sql/FeatureProbeTests.cs` (RIGHT JOIN), `Compiler/PlanInvariantValidatorTests.cs`, `Sql/SqliteDifferentialTests.cs`.

## How to change it

- New heuristic reorder: add a method to `PhysicalJoinReorderRules.Apply`. It runs before `JoinOrderPlanner`, so the cost-based planner sees your output as the identity order. Copy items with `CloneFromItem` (it does not copy `FuncName`/`FuncArgs`; only use it for plain tables).
- New strategy: add a `PhysicalPlanKind`, choose it in `ChooseJoinKind`, realise it in `AnalyzePhysicalJoins` and the loop-open/loop-tail code in `EmitSelect` and `JoinTailCompilation`, and also in the aggregate join paths (`GroupedAggregateStartup`, `NoGroupAggregateCompilation`). Update `PlanInvariantValidator`.
- Test with LEFT JOIN null rows, NULL join keys, duplicate keys, mixed integer/real keys, and `SELECT *` column order.

## Known issues and risks

All reproduced with the Release build unless marked.
- **RIGHT JOIN with `SELECT *`.** `SELECT * FROM a RIGHT JOIN b ON b.aid = a.id` returns b's columns first and wrong `a.id` values (`(10,1,b10,10,a1)` instead of `(1,a1,10,1,b10)`; the unmatched row shows `a.id = 11` instead of NULL). Cause: `NormalizeRightJoins` swaps FROM items, so `*` expands in the new order. Explicit column lists returned correct values.
- **RIGHT JOIN after another join.** `a JOIN b ON .. RIGHT JOIN c ON c.bid = b.id` returns 4 rows of mostly NULLs instead of `(a1,b10,c100),(NULL,NULL,c101)`. `NormalizeRightJoins` swaps only adjacent items (b and c), which is not equivalent to `c LEFT JOIN (a JOIN b)`; the moved item also keeps the RIGHT JOIN's ON while being made the driving item.
- **`NormalizeRightJoins` drops table-valued functions.** The rebuilt `FromItem`s copy `TableName`, `SubSelect`, `ValuesList` but not `FuncName`/`FuncArgs`. Unverified at runtime.
- **Hash join key equality differs from SQL.** `l.k = r.k` with `l.k = 1` and `r.k` in (1.0, 1) returns only the integer match when planned as `HashJoin`; `SELECT count(*)` over the same join returns 2 (correct). Planner side: `ChooseJoinKind` picks `HashJoin` for any `=` without an index; key hashing is in Execution.
- **Plan label vs execution.** `IndexedJoin` labelled for a partial index runs as a nested loop ([core-models.md](core-models.md)).
- **Dead code.** `QueryJoinPlanner` (no references anywhere), `HashJoinBuilder` (used only by `QueryJoinPlanner` and `HashJoinTests`), `PhysicalPlanCompiler.TryCompileSimpleNestedLoopJoin` (no callers). `QueryJoinPlanner.PlanJoins` contains a local named `hashKeyy`.
- **Unqualified columns in `JoinOrderPlanner`.** `TryGetInnerColumn` requires `expr.TableName == innerAlias`, so ON clauses with unqualified columns are never probe-able and block reordering (performance only).
