# Window functions

**Purpose.** Compiles SELECTs that contain window functions (`... OVER (...)`): five streaming fast paths for common single-window shapes, and a general sorter-based path for everything else.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Windows/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Called from `PhysicalSelectCompiler.TryCompilePhysicalFastPath` (fast paths) and `EmitSelect` (`TryCompilePhysicalWindowSelect`). Named windows (`WINDOW w AS (...)`) are resolved earlier by `AnalyzePhysicalResultShape` -> `ResolveWindowNames` using a dictionary from `WindowDictionaryPool`. Uses sorter opcodes and index-order helpers from [sorting.md](sorting.md). Tier 1 does not compile window queries (`PhysicalPlanCompiler.TryCompile` rejects with "window SELECT is not supported by physical-plan codegen").

## Key types

| Method | File | Role |
|---|---|---|
| `TryCompileStreamingBoundedRowsSumWindow` / `TryGetBoundedRowsSumWindow` | `PhysicalSelectCompiler.WindowFastPathCompilation.cs` | `SUM(col) OVER (ORDER BY rowid ROWS BETWEEN n PRECEDING AND m FOLLOWING)` |
| `TryCompileStreamingLagLeadDiffWindow` / `TryGetLagLeadDiffWindow` | same | `col - LAG(col)`/`LEAD` style differences in rowid order |
| `TryCompileStreamingRankDenseRankWindow` / `TryGetRankWindow` | same | `RANK()`/`DENSE_RANK()` with one ORDER BY key |
| `TryCompileStreamingPartitionedRowNumberWindow` / `TryGetStreamingPartitionedRowNumber` | same | `ROW_NUMBER() OVER (PARTITION BY .. ORDER BY ..)` via an index (`TryUseIndexForPartitionedWindowOrder`) |
| `TryCompileStreamingOrderedRunningWindow` / `TryGetStreamingRunningWindow` | same | One `ROW_NUMBER`/`COUNT`/`SUM`/`TOTAL` with one ascending ORDER BY key, default frame, no PARTITION BY, read in rowid or index order |
| `CanUseCoveredIndexWindowResult`, `EmitCoveredIndexWindowColumn` | same | Index-only output for the running/row-number paths |
| `TryCompilePhysicalWindowSelect` | `PhysicalSelectCompiler.WindowCompilation.cs` | General path |
| `SplitWindowSpecs` | `PhysicalSelectCompiler.WindowSpecSplitting.cs` | Rewrites SELECTs the general path cannot run in one pass into nested derived tables, one window spec per level |
| `TryCompileWindowValueFunction` | `Compiler/Expressions/ExprCompiler.WindowValues.cs` | LAG/LEAD and FIRST_VALUE/LAST_VALUE/NTH_VALUE inside the general path |
| `IsDefaultFrame`, `IsRangeIncrementalOptimized`, `EmitPeerKeyMismatchJump`, `EmitRangeForwardPeerScan`, `EmitPartitionEndScan`, `EmitPartitionRowCountScan`, `EmitCumeDistScan`, `EmitFrameBounds`, `EmitFrameWindowAgg` | `PhysicalSelectCompiler.Compiler.Windows.cs` | Frame helpers for the general path |

## Flow

### Fast paths
All five run inside `TryCompilePhysicalFastPath` before the general path, in the order listed above. Common guards: single base table, no WHERE/GROUP BY/HAVING/DISTINCT/outer ORDER BY/OFFSET/WITH TIES (exact set differs per method), exactly one window expression, plain column arguments. Fast paths that choose an index skip partial indexes (`index.WhereExpr != null`).

### Splitting (`SplitWindowSpecs`, run by `SelectNormalizer.NormalizeForCompilation` before `QueryOptimizer`)
A non-compound, non-aggregate SELECT is rewritten when its window functions use more than one (PARTITION BY, ORDER BY)
pair, when it is DISTINCT, when a window-containing result expression also reads a plain column, or when ORDER BY
holds a window function that is not a result column. Named windows are resolved first. Level 1 is
`SELECT <every referenced column> AS __window_cN, <windows of one spec> AS __window_wN FROM <original FROM> WHERE ...`
(it keeps the CTEs); each further level selects all earlier outputs plus the windows of the next spec from the level
below; the outer SELECT keeps DISTINCT, ORDER BY, LIMIT and OFFSET and only reads `__window_*` columns, so it has no
window functions. Specs are processed in reverse order of first appearance, like SQLite, so rows that tie in a later
window's ORDER BY keep the previous level's order. Result names come from `DerivedTableColumns.OutputNameOverrides`
on the original AST. The rewrite declines (and the general path still raises its error) for aggregates, GROUP BY,
subqueries in the result or ORDER BY, and columns that cannot be resolved to exactly one FROM item.
`QueryOptimizer` must not undo it: `CanFlattenSimpleDerivedTable` rejects subqueries with window functions, and
`CollapseSingleDerivedWrappers` does not merge a window subquery into an outer SELECT that has ORDER BY or computes
expressions.

### General path (`TryCompilePhysicalWindowSelect`)
1. Every window function in the SELECT must have the same PARTITION BY and ORDER BY (`EnsureSingleWindowOrdering`, compared as serialized SQL); otherwise compilation fails with "window functions with different PARTITION BY or ORDER BY in one SELECT are not supported" (only reachable when `SplitWindowSpecs` declined). A RANGE/GROUPS frame without a window ORDER BY whose bounds are UNBOUNDED PRECEDING/CURRENT ROW .. CURRENT ROW/UNBOUNDED FOLLOWING covers the whole partition (all rows are peers), so `ExpandUnorderedPeerFrames` replaces it with ROWS UNBOUNDED PRECEDING .. UNBOUNDED FOLLOWING before planning.
2. Sorter row layout: the sort keys (partition keys, then window order keys; one NULL placeholder key when there are none, `sorterKeySlots`), followed by data columns numbered from 0: non-window result columns, then LAG/LEAD arguments (`lagLeadSorterCols`), then aggregate arguments (`aggWinArgCols`).
3. Scan the source and insert every row into the window sorter.
4. Drain in sorted order, tracking partition boundaries; compute ranking functions, LAG/LEAD, NTILE/PERCENT_RANK/CUME_DIST (which need partition row counts), and aggregate windows. With a window ORDER BY, RANGE default frames extend to peers (`EmitRangeForwardPeerScan` for COUNT; `EmitRangePeerGroupSum` for SUM/TOTAL steps the whole peer group once at its first row); explicit frames use `EmitFrameWindowAgg`.
   Peers are rows whose sort keys (partition keys and every window ORDER BY key, NULLs equal) all match the current row's keys in `WindowCurKeyBase` (`EmitPeerKeyMismatchJump`), so a peer scan never leaves the partition. Whenever a sort key exists and an aggregate, LAG/LEAD or value function is present, the row count is pre-scanned and, with PARTITION BY, the partition end (`EmitPartitionEndScan`) bounds every forward scan and frame end; `ROWS n FOLLOWING` used to read into the next partition.
   `EmitFrameBounds` computes `[start, end]` sorter indexes for a frame; `EmitFrameWindowAgg` and the value functions share it. LAG/LEAD read `WindowRowReg` ± offset and return the default (or NULL) outside `[WindowPartStartReg, WindowPartLastReg]`; FIRST_VALUE/LAST_VALUE/NTH_VALUE read the frame start, end or start + n − 1 (`CompileContext.WindowValueFrames`). They used to index the sorter with the partition-relative row number and ignore frames.
   SUM, TOTAL and AVG never add with `Opcode.Add`: each has an aggregate accumulator register (`sumAccumulators`) stepped with `AggStep` of `sum`/`total`/`avg` (the `SumAccumulator` compensated sum that plain aggregates use) and read with the non-destructive `AggValue`. Explicit frames are incremental like SQLite's window.c (`EmitIncrementalFrameSum`): per partition (detected by `wPartStartReg` changing) rows leaving the frame get `AggInverse` before rows entering get `AggStep`, or step then inverse when the frame starts FOLLOWING, so results match SQLite to the last bit. Partition changes reset the accumulator with `AggFinal` into a scratch register.
5. If the outer query has ORDER BY, results go through a second sorter. Outer ORDER BY keys that contain a window function are computed at output time (with the result-register maps), not stored before the window pass.

Before step 1, `RewriteWindowSumTotal` rewrites `SUM(x) OVER w` to `CASE WHEN COUNT(x) OVER w = 0 THEN NULL ELSE SUM(x) OVER w END` and `TOTAL(x) OVER w` to `TOTAL(x) OVER w + 0.0`, because every accumulator starts at integer 0. The rewrite mutates the expression node in place, so outer ORDER BY items that reference it see the same value. The running fast path declines TOTAL and declines SUM unless the argument is NOT NULL or the rowid (`WindowArgumentNeverNull`); its SUM steps an `AggStep sum` accumulator and reads it with `AggValue` (`EmitSumAccumulatorStep`), like the general path. The bounded-rows SUM path (`Opcode.MovingSumRowsResult`, `VdbeExecutor.MovingWindows.cs`) keeps a `SumAccumulator` in `MovingSumRowsRuntimeState`: entering rows are added (integers exactly, REAL and numeric text through the compensated sum) and leaving rows removed with `RemoveInteger`/`RemoveReal` in the same order as the general path's inverse/step, so results match to the last bit and overflow raises "integer overflow" (`SetSumResult`). It stops after the last input row and declines columns with an ADD COLUMN default.

`PhysicalSelectCompiler.Compiler.Windows.cs` holds the specialised physical-plan emission for SELECT shapes that the generic node emitter does not handle (frame bounds, peer scans, ranking helpers).

## Invariants

- The general path supports one (PARTITION BY, ORDER BY) pair per SELECT and enforces it; `SplitWindowSpecs` feeds it one pair per level. Window AVG is computed as REAL and is NULL when no input value is non-NULL (`ExprCompiler`, window aggregate finalization).
- Window and aggregate together (`resultShape.IsAggregate`) are not handled here (`TryCompilePhysicalWindowSelect` returns false); they go to the aggregate path.

## Process-wide state

`WindowDictionaryPool` (static `ObjectPool<WindowSpecDictionary>`, max 128) is used by `AnalyzePhysicalResultShape` for named windows; rent and return happen in the same call and `Reset` clears the dictionary.

## Tests

`Sql/WindowFrameDifferentialTests.cs` (peers, partition-bounded frames, value functions, several specs, streaming sums vs the general path), `Sql/WindowDifferentialTests.cs`, `Sql/WindowTests.cs`, `Sql/ArithmeticAndWindowNullDifferentialTests.cs` (NULL-only frames, TOTAL type, fast vs general path), `Execution/SorterAndWindowTests.cs`, `Execution/WindowDictionaryPoolTests.cs` (one end-to-end window test that asserts only the row count), `Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Durability/SemanticDurabilityDifferentialTests.cs`, `Performance/SorterAndPatternPerformanceTests.cs`.

## How to change it

- New window fast path: add a `TryCompileStreaming*` method and call it in `TryCompilePhysicalFastPath` before the general path. Reject partitions/frames you do not implement explicitly; reject partial indexes; handle NULLs in ORDER BY keys and ties (peers) for RANGE frames.
- Several specs are handled by `SplitWindowSpecs`, not by the general path. A new shape the general path cannot run in one pass should be added to `NeedsWindowSplit` rather than patched into the sorter pass.
- Test every change against SQLite with: several windows with different specs, `OVER ()`, `OVER (PARTITION BY x)` without ORDER BY, peers (duplicate order keys), and an outer ORDER BY.

## Known issues and risks

All reproduced with the Release build on `w(id, g, v) = (1,1,30),(2,1,10),(3,2,20)`.
- Window aggregates other than SUM/TOTAL/AVG/COUNT/MIN/MAX (for example `group_concat(x) OVER (...)`) return NULL instead of being computed; GROUPS frames are treated like ROWS.
- RANGE frames with an offset compare the first window ORDER BY key only (SQLite requires exactly one key there) and do not handle DESC or NULL keys.
- Rows that tie in a ROWS frame's ORDER BY come out in sorter order; SQLite's tie order can differ, so such frames are only comparable on unique keys.
- `SplitWindowSpecs` declines aggregates with windows and subqueries in the result list; those still fail with the "different PARTITION BY or ORDER BY" error when the specs differ.
- **Weak test coverage.** `WindowDictionaryPoolTests.SelectCompiler_WindowFunctionQuery_ExecutesCorrectly` runs `SUM(amount) OVER (PARTITION BY year)` but asserts only `rows.Count == 3`.
