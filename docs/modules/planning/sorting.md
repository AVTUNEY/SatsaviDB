# Sorting and index-provided order

**Purpose.** Decides whether ORDER BY needs a sorter or can be satisfied by scan order (rowid order, an index in forward or reverse direction, IN values streamed in sorted order), and emits sorter setup, top-K pruning and sorter drains.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Sorting/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Tier 1 emitters (`PhysicalPlanCompiler.*`) and tier 2 `EmitSelect`, aggregate and window code. Runtime: `SorterOpen`, `SorterInsert`, `SorterCheck`, `SorterCheckColumnProduct`, `Vdbe.SortMetadata` (`Compiler/Schema/SortMetadata.cs`). In tier 1 the decision to sort is made earlier, by `LogicalPhysicalPlanBuilder.BuildSort` (Compiler/Logical), which omits the `Sort` node when the child's `ProvidedOrdering` satisfies ORDER BY.

## Key types

| Type / method | File | Role |
|---|---|---|
| `SortState`, `EmitSortSetup`, `EmitSortDrain`, `CanUseSorterCheck`, `FindSortKeyIndex` | `PhysicalPlanCompiler.SortEmitter.cs` | Tier-1 sorter (fixed cursor 2) |
| `TryGetRequestedIndexDirection`, `CanUseReverseRowidRangeOrder`, `CanUseReverseIndexRangeOrder`, `CanUseReverseIndexEqualityPrefixOrder`, `CanStreamIndexMultiPointInOrder` | `PhysicalPlanCompiler.IndexOrder.cs` | Tier-1 reverse-scan and ordered-IN checks |
| `PlanPhysicalOrderHandling` -> `TryFindSingleTableOrderIndex`, `TrySkipSorterForRowidPreservingJoin`, `TryUsePlannedSingleTableOrder` | `PhysicalSelectCompiler.OrderPlanning.cs` | Tier-2 order decisions (`PhysicalOrderPlanning`) |
| `SetupPhysicalOrderOutput`, `SetupPhysicalAggregateOrderOutput`, `SetupPhysicalAggregateOutputState` | `PhysicalSelectCompiler.OrderSetup.cs` | Tier-2 sorter allocation and `SorterOpen` |
| `TryUseIndexForSingleColumnOrder`, `TryUseIndexForEqualityPrefixOrder`, `TryOrderLiteralInValuesForIndexOrder`, `LiteralExprComparer` | `PhysicalSelectCompiler.OrderAccessPlanning.cs` | Shared index-order helpers (also used by window fast paths) |
| `TryCompilePhysicalOrderedIndexShortcut` | `PhysicalSelectCompiler.OrderedIndexCompilation.cs` | Single-table ORDER BY answered by walking an index |
| `ExternalSorter` | `ExternalSorter.cs` | Not used by the compiler (tests only) |

## Flow (tier 2, `PlanPhysicalOrderHandling`)

1. `TryFindSingleTableOrderIndex` (one cursor, no GROUP BY, ORDER BY all plain columns):
   - ORDER BY a single forward rowid/IPK column, no DISTINCT, no windows -> `CanSkipSorter`.
   - else the first index whose leading columns equal the ORDER BY columns with the same direction -> `MatchingCompositeIndex`; else one with all directions inverted -> same with `ReverseIndexScan`.
2. `TrySkipSorterForRowidPreservingJoin`: joins whose output order follows the outer rowid. The outer table must be read in rowid order: not FTS5/R-tree/view, and no index scan planned for its WHERE (`OuterScanFollowsRowidOrder` repeats `TryPlanOuterIndexScan`); otherwise `ORDER BY a.id` came out in index order.
3. `TryUsePlannedSingleTableOrder`: uses the planned access path (equality prefix order, or ordered literal IN values) -> `PlannedIndexProvidesOrder`.
4. `WITH TIES` resets all three flags (always sort).
5. `SetupPhysicalOrderOutput`: no sorter when skipping; an index cursor when `MatchingCompositeIndex`; otherwise `SorterOpen` with per-key DESC flags and collations from `ExprCompiler.GetOrderByCollation`.

### Top-K
- When `SqlCompilerUtilities.TryGetTopKRowCount(limit, offset, withTies)` succeeds and the query is not DISTINCT, the sorter gets `SortMetadata { UseExternalSort = true, Limit = k }`.
- The tier-2 generic loop additionally emits `SorterCheck` (or `SorterCheckColumnProduct` for `ORDER BY a * b`) to skip rows that cannot enter the top K, only for an integer-literal LIMIT in `1..int.MaxValue`, no OFFSET, no WITH TIES; the `SorterInsert` then gets `P5 = 1`. Tier 1 does the same via `CanUseSorterCheck`.

### Tier 1
- `EmitIndexRangeProjection` and friends decide reverse scans locally (`TryGetRequestedIndexDirection`, `CanUseReverseIndexRangeOrder`). Ordered IN-list scans are delegated to tier 2 by rejecting (`CanStreamIndexMultiPointInOrder` -> "ordered IN index stream requires the specialized multi-point emitter").
- `EmitSortDrain` applies OFFSET and LIMIT while reading the sorter.

## Invariants

- A sorter is keyed `[ORDER BY values..., result columns...]`; drains copy the tail into the result row.
- Index order is trusted to equal SQL order. Nothing checks collation, `NullsLast`, or that the scan covers a single contiguous index range before skipping the sorter (see issues).
- `TryFindSingleTableOrderIndex` only picks an index without expression columns whose partial predicate (if any) the WHERE implies (`IsOrderIndexUsable`); `FindDistinctCoveringIndex` only picks `IndexUsability.IsFullColumnIndex` indexes.

## Process-wide state

`LiteralExprComparer.Instance` (immutable). Nothing else.

## Tests

`Execution/SorterAndWindowTests.cs`, `Execution/SortBufferPoolTests.cs`, `Sql/LimitPushdownTests.cs`, `Sql/WithTiesTests.cs`, `Performance/SorterAndPatternPerformanceTests.cs`, `Compiler/PhysicalPlanCompilerTests.cs` (reverse index range order), `Compiler/QueryOptimizationTests.cs` (`ExternalSorter` unit tests).

## How to change it

- To let a new access path skip the sorter, prove all of: the scan is one contiguous ascending (or descending) index range; the index is not partial; the index collation equals the ORDER BY collation; NULL placement matches; no DISTINCT/WITH TIES interaction. Add a differential test for each.
- In tier 1, sorter elision happens in `LogicalPhysicalPlanBuilder` (other area); emitters only see `needsSort`. Any new tier-1 access kind must be checked there too.

## Known issues and risks

All reproduced with the Release build.
- **Tier 1 drops ORDER BY for IN-list scans.** Index on `n`: `SELECT id, n FROM t WHERE n IN (13, 12) ORDER BY n` returns `(2,13),(1,12)`. `LogicalPhysicalPlanBuilder.AddIndexProperties` marks every index access node, including `IndexMultiPointScan`, as providing index order, so `BuildSort` drops the `Sort` node and `needsSort` is false in `EmitIndexMultiPointProjection`. `CanStreamIndexMultiPointInOrder` is never reached.
- **Tier 1 drops ORDER BY for LIKE-prefix scans.** Index on `s`: `SELECT s FROM t WHERE s LIKE 'ab%' ORDER BY s` returns `abz, Abb, aBm, ABa` (one range per case variant, concatenated). SQLite returns `ABa, Abb, aBm, abz`. Same cause.
- **Collation ignored.** On a `COLLATE NOCASE` column, adding an index changes `ORDER BY name` output to binary order.
- **NULLS FIRST/LAST ignored.** `ORDER BY n NULLS LAST` returns the NULL row first with and without an index. `OrderByItem.NullsLast` is copied by `QueryOptimizer` and `Binder` but no sorter setup or order check reads it. Wider than planning, but every planner order check would also need it.
- **Case-sensitive column match.** `TryFindSingleTableOrderIndex` compares `idx.Columns[i] != orderByColumns[i]` with ordinal case-sensitive `!=`, unlike the rest of the planner (`OrdinalIgnoreCase`). Performance only.
- **`LiteralExprComparer` vs index order.** Strings are compared with `string.CompareOrdinal` (UTF-16), the index uses byte order of UTF-8; supplementary characters vs U+E000..U+FFFF can sort differently. Unverified at runtime.
- **Dead code.** `ExternalSorter` (`ShouldUseExternalSort`, comparators, `IsCostBeneficial`) is referenced only by `QueryOptimizationTests`. `ClauseOptimizer.CanUseTopKHeap` and `IsSimpleCountStar` have no references.
