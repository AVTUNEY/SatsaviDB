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
| `IsDefaultFrame`, `IsRangeIncrementalOptimized`, `EmitRangeForwardPeerScan`, `EmitPartitionEndScan`, `EmitPartitionRowCountScan`, `EmitCumeDistScan`, `EmitFrameWindowAgg` | `PhysicalSelectCompiler.Compiler.Windows.cs` | Frame helpers for the general path |

## Flow

### Fast paths
All five run inside `TryCompilePhysicalFastPath` before the general path, in the order listed above. Common guards: single base table, no WHERE/GROUP BY/HAVING/DISTINCT/outer ORDER BY/OFFSET/WITH TIES (exact set differs per method), exactly one window expression, plain column arguments. Fast paths that choose an index skip partial indexes (`index.WhereExpr != null`).

### General path (`TryCompilePhysicalWindowSelect`)
1. Every window function in the SELECT must have the same PARTITION BY and ORDER BY (`EnsureSingleWindowOrdering`, compared as serialized SQL); otherwise compilation fails with "window functions with different PARTITION BY or ORDER BY in one SELECT are not supported". A RANGE/GROUPS frame without a window ORDER BY whose bounds are UNBOUNDED PRECEDING/CURRENT ROW .. CURRENT ROW/UNBOUNDED FOLLOWING covers the whole partition (all rows are peers), so `ExpandUnorderedPeerFrames` replaces it with ROWS UNBOUNDED PRECEDING .. UNBOUNDED FOLLOWING before planning.
2. Sorter row layout: the sort keys (partition keys, then window order keys; one NULL placeholder key when there are none, `sorterKeySlots`), followed by data columns numbered from 0: non-window result columns, then LAG/LEAD arguments (`lagLeadSorterCols`), then aggregate arguments (`aggWinArgCols`).
3. Scan the source and insert every row into the window sorter.
4. Drain in sorted order, tracking partition boundaries; compute ranking functions, LAG/LEAD, NTILE/PERCENT_RANK/CUME_DIST (which need partition row counts), and aggregate windows. With a window ORDER BY, RANGE default frames extend to peers (`EmitRangeForwardPeerScan` for COUNT; `EmitRangePeerGroupSum` for SUM/TOTAL steps the whole peer group once at its first row); explicit frames use `EmitFrameWindowAgg`.
   SUM, TOTAL and AVG never add with `Opcode.Add`: each has an aggregate accumulator register (`sumAccumulators`) stepped with `AggStep` of `sum`/`total`/`avg` (the `SumAccumulator` compensated sum that plain aggregates use) and read with the non-destructive `AggValue`. Explicit frames are incremental like SQLite's window.c (`EmitIncrementalFrameSum`): per partition (detected by `wPartStartReg` changing) rows leaving the frame get `AggInverse` before rows entering get `AggStep`, or step then inverse when the frame starts FOLLOWING, so results match SQLite to the last bit. Partition changes reset the accumulator with `AggFinal` into a scratch register.
5. If the outer query has ORDER BY, results go through a second sorter. Outer ORDER BY keys that contain a window function are computed at output time (with the result-register maps), not stored before the window pass.

Before step 1, `RewriteWindowSumTotal` rewrites `SUM(x) OVER w` to `CASE WHEN COUNT(x) OVER w = 0 THEN NULL ELSE SUM(x) OVER w END` and `TOTAL(x) OVER w` to `TOTAL(x) OVER w + 0.0`, because every accumulator starts at integer 0. The rewrite mutates the expression node in place, so outer ORDER BY items that reference it see the same value. The running fast path declines TOTAL and declines SUM unless the argument is NOT NULL or the rowid (`WindowArgumentNeverNull`); the bounded-rows SUM path tracks a non-NULL count itself, stops after the last input row, and declines columns with an ADD COLUMN default.

`PhysicalSelectCompiler.Compiler.Windows.cs` holds the specialised physical-plan emission for SELECT shapes that the generic node emitter does not handle (frame bounds, peer scans, ranking helpers).

## Invariants

- The general path supports one (PARTITION BY, ORDER BY) pair per SELECT and enforces it. Window AVG is computed as REAL and is NULL when no input value is non-NULL (`ExprCompiler`, window aggregate finalization).
- Window and aggregate together (`resultShape.IsAggregate`) are not handled here (`TryCompilePhysicalWindowSelect` returns false); they go to the aggregate path.

## Process-wide state

`WindowDictionaryPool` (static `ObjectPool<WindowSpecDictionary>`, max 128) is used by `AnalyzePhysicalResultShape` for named windows; rent and return happen in the same call and `Reset` clears the dictionary.

## Tests

`Sql/WindowTests.cs`, `Sql/ArithmeticAndWindowNullDifferentialTests.cs` (NULL-only frames, TOTAL type, fast vs general path), `Execution/SorterAndWindowTests.cs`, `Execution/WindowDictionaryPoolTests.cs` (one end-to-end window test that asserts only the row count), `Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Durability/SemanticDurabilityDifferentialTests.cs`, `Performance/SorterAndPatternPerformanceTests.cs`.

## How to change it

- New window fast path: add a `TryCompileStreaming*` method and call it in `TryCompilePhysicalFastPath` before the general path. Reject partitions/frames you do not implement explicitly; reject partial indexes; handle NULLs in ORDER BY keys and ties (peers) for RANGE frames.
- Fixing the general path to support several windows needs one sort pass per distinct (PARTITION BY, ORDER BY) pair or a different design; at minimum, reject queries with more than one distinct window spec so they fail loudly instead of returning wrong values.
- Test every change against SQLite with: several windows with different specs, `OVER ()`, `OVER (PARTITION BY x)` without ORDER BY, peers (duplicate order keys), and an outer ORDER BY.

## Known issues and risks

All reproduced with the Release build on `w(id, g, v) = (1,1,30),(2,1,10),(3,2,20)`.
- **Several window specs are rejected**, not computed (one sort pass per spec is not implemented).
- The streaming fast paths (`TryCompileStreamingOrderedRunningWindow` with `Opcode.Add`, the integer-only `MovingSumRows` executor path) still add without compensation and do not raise `integer overflow`.
- Peer groups compare only the first window ORDER BY key and stop at a NULL key (`EmitRangeForwardPeerScan`, `EmitRangePeerGroupSum`), so `OVER (ORDER BY a, b)` groups rows by `a` alone (observed). `ROWS BETWEEN n FOLLOWING AND m FOLLOWING` inside a partition reads rows of the next partition (observed).
- **Weak test coverage.** `WindowDictionaryPoolTests.SelectCompiler_WindowFunctionQuery_ExecutesCorrectly` runs `SUM(amount) OVER (PARTITION BY year)` but asserts only `rows.Count == 3`, so the wrong values above pass.
