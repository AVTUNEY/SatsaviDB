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
1. Pick one window specification for the whole query: the first window function found with an OVER ORDER BY supplies `overOrderBy`; the first found with PARTITION BY supplies `partitionBy` (`FindWindowFuncWithOverOrderBy`, `FindWindowFuncWithOverPartition`).
2. Sorter row layout: the sort keys (partition keys, then window order keys), followed by data columns numbered from 0: non-window result columns, then LAG/LEAD arguments (`lagLeadSorterCols`), then aggregate arguments (`aggWinArgCols`).
3. Scan the source and insert every row into the window sorter.
4. Drain in sorted order, tracking partition boundaries; compute ranking functions, LAG/LEAD, NTILE/PERCENT_RANK/CUME_DIST (which need partition row counts), and aggregate windows. With a window ORDER BY, RANGE default frames extend to peers (`EmitRangeForwardPeerScan`, incremental for SUM/COUNT/TOTAL); explicit frames use `EmitFrameWindowAgg`.
5. If the outer query has ORDER BY, results go through a second sorter.

## Invariants

- The general path assumes every window function in the SELECT shares one PARTITION BY and one ORDER BY. Nothing enforces or checks this.
- Window and aggregate together (`resultShape.IsAggregate`) are not handled here (`TryCompilePhysicalWindowSelect` returns false); they go to the aggregate path.

## Process-wide state

`WindowDictionaryPool` (static `ObjectPool<WindowSpecDictionary>`, max 128) is used by `AnalyzePhysicalResultShape` for named windows; rent and return happen in the same call and `Reset` clears the dictionary.

## Tests

`Sql/WindowTests.cs`, `Execution/SorterAndWindowTests.cs`, `Execution/WindowDictionaryPoolTests.cs` (one end-to-end window test that asserts only the row count), `Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Durability/SemanticDurabilityDifferentialTests.cs`, `Performance/SorterAndPatternPerformanceTests.cs`.

## How to change it

- New window fast path: add a `TryCompileStreaming*` method and call it in `TryCompilePhysicalFastPath` before the general path. Reject partitions/frames you do not implement explicitly; reject partial indexes; handle NULLs in ORDER BY keys and ties (peers) for RANGE frames.
- Fixing the general path to support several windows needs one sort pass per distinct (PARTITION BY, ORDER BY) pair or a different design; at minimum, reject queries with more than one distinct window spec so they fail loudly instead of returning wrong values.
- Test every change against SQLite with: several windows with different specs, `OVER ()`, `OVER (PARTITION BY x)` without ORDER BY, peers (duplicate order keys), and an outer ORDER BY.

## Known issues and risks

All reproduced with the Release build on `w(id, g, v) = (1,1,30),(2,1,10),(3,2,20)`.
- **Only the first window spec is used.** `SELECT id, row_number() OVER (ORDER BY v), row_number() OVER (ORDER BY id DESC) FROM w ORDER BY id` returns `(1,3,3),(2,1,1),(3,2,2)`; the second column should be `3,2,1`. Cause: step 1 of the general path.
- **Unordered window frames are computed as running values.** `sum(v) OVER (PARTITION BY g)` returns `30, 40, 20` instead of `40, 40, 20`; `count(*) OVER (PARTITION BY g)` returns `1, 2, 1` instead of `2, 2, 1`. With no window ORDER BY every row of the partition is a peer, but the peer-extension code in `TryCompilePhysicalWindowSelect` is guarded by `nWinOrderBy > 0`.
- **`OVER ()` with an outer ORDER BY returns wrong columns.** `SELECT id, sum(v) OVER () FROM w ORDER BY id` returns `(30,1),(10,3),(20,6)`: the first column holds `v` and the second a running sum of `id`. SQLite returns `(1,60),(2,60),(3,60)`. Root cause not isolated; it is in the general path.
- **Weak test coverage.** `WindowDictionaryPoolTests.SelectCompiler_WindowFunctionQuery_ExecutesCorrectly` runs `SUM(amount) OVER (PARTITION BY year)` but asserts only `rows.Count == 3`, so the wrong values above pass.
