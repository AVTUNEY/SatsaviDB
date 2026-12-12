# Window functions

**Purpose.** Compiles SELECTs that contain window functions (`... OVER (...)`): five streaming fast paths for common single-window shapes, and a general sorter-based path for everything else.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Windows/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Called from `PhysicalSelectCompiler.TryCompilePhysicalFastPath` (fast paths) and `EmitSelect` (`TryCompilePhysicalWindowSelect`). Named windows are gone before planning starts: `NameResolver` calls `WindowSpecResolver.Resolve`, which uses a dictionary from `WindowDictionaryPool` and clears `Select.WindowDefs`. Uses sorter opcodes and index-order helpers from [sorting.md](sorting.md). Tier 1 does not compile window queries (`PhysicalPlanCompiler.TryCompile` rejects with "window SELECT is not supported by physical-plan codegen").

## Key types

| Method | File | Role |
|---|---|---|
| `TryCompileStreamingBoundedRowsSumWindow` / `TryGetBoundedRowsSumWindow` | `PhysicalSelectCompiler.WindowFastPathCompilation.cs` | `SUM(col) OVER (ORDER BY rowid ROWS BETWEEN n PRECEDING AND m FOLLOWING)` |
| `TryCompileStreamingLagLeadDiffWindow` / `TryGetLagLeadDiffWindow` | same | `col - LAG(col)`/`LEAD` style differences in rowid order |
| `TryCompileStreamingRankDenseRankWindow` / `TryGetRankWindow` | same | `RANK()`/`DENSE_RANK()` with one ORDER BY key |
| `TryCompileStreamingPartitionedRowNumberWindow` / `TryGetStreamingPartitionedRowNumber` | same | `ROW_NUMBER() OVER (PARTITION BY .. ORDER BY ..)` via an index (`TryUseIndexForPartitionedWindowOrder`) |
| `TryCompileStreamingOrderedRunningWindow` / `TryGetStreamingRunningWindow` | same | One `ROW_NUMBER`/`COUNT`/`SUM`/`TOTAL` with one ascending ORDER BY key, default frame, no PARTITION BY, read in rowid or index order |
| `CanUseCoveredIndexWindowResult`, `EmitCoveredIndexWindowColumn` | same | Index-only output for the running/row-number paths |
| `TryCompilePhysicalWindowSelect`, `WindowSelectEmitter` | `PhysicalSelectCompiler.WindowCompilation.cs` | General path |
| `WindowSourceIsolation` | `WindowSourceIsolation.cs` | Moves aggregates, GROUP BY, outer joins and subqueries below the window functions |
| `SplitWindowSpecs` | `PhysicalSelectCompiler.WindowSpecSplitting.cs` | Rewrites SELECTs the general path cannot run in one pass into nested derived tables, one window spec per level |
| `WindowSpecResolver` | `Compiler/Binding/WindowSpecResolver.cs` | Expands `OVER name`, `OVER (name ...)` and `WINDOW` chains during name resolution |
| `IsRunningRowsFrame`, `HasWindowFunc`, `CollectWindowFuncExprs` | `PhysicalSelectCompiler.Compiler.Windows.cs` | Shared helpers |
| `WindowRow`, `WindowFrame`, `WindowFrameOffset`, `WindowAggregate`, `WindowValue` | `Execution/Windows/VdbeExecutor.WindowOps.cs` | Run-time operators ([../execution/joins-and-windows.md](../execution/joins-and-windows.md)) |

## Flow

### Fast paths
All five run inside `TryCompilePhysicalFastPath` before the general path, in the order listed above. Common guards: single base table, no WHERE/GROUP BY/HAVING/DISTINCT/outer ORDER BY/OFFSET/WITH TIES (exact set differs per method), exactly one window expression, plain column arguments. Fast paths that choose an index skip partial indexes (`index.WhereExpr != null`). They decline everything they do not compute: FILTER, EXCLUDE, reversed NULL placement (`OrderByItem.ReversesNulls`) and, in the running path, every frame except `ROWS UNBOUNDED PRECEDING .. CURRENT ROW` (`IsRunningRowsFrame`; GROUPS and RANGE end at the last peer). `RANK`/`DENSE_RANK` treat NULL keys as peers of each other (`NeNull`). `Sql/WindowFrameSpecificationDifferentialTests.cs` runs each shape on the fast and the general path and compares both with SQLite.

### Isolation (`WindowSourceIsolation.Apply`, first step of `SelectNormalizer.NormalizeForCompilation`)
SQLite evaluates window functions after joins, GROUP BY and HAVING. When a SELECT with window functions also has an aggregate,
GROUP BY, HAVING, an outer join or a subquery in its result columns or ORDER BY, every maximal subexpression that reads the row
but holds no window function becomes a `__window_vN` column of a derived table that keeps FROM, WHERE, GROUP BY, HAVING and the
CTEs; the outer SELECT keeps the window functions, DISTINCT, ORDER BY and LIMIT. GROUP BY ordinals are replaced first.

### Splitting (`SplitWindowSpecs`, run after isolation and before `QueryOptimizer`)
A non-compound, non-aggregate SELECT is rewritten when its window functions use more than one (PARTITION BY, ORDER BY)
pair, when it is DISTINCT, when a window-containing result expression also reads a plain column, or when ORDER BY
holds a window function that is not a result column. Level 1 is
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

### General path (`WindowSelectEmitter`)
1. Every window function must have the same PARTITION BY and ORDER BY (`EnsureSingleWindowOrdering`); otherwise compilation fails with "window functions with different PARTITION BY or ORDER BY in one SELECT are not supported" (only reachable when `SplitWindowSpecs` declined).
2. Sorter row: the sort keys (partition keys, then window ORDER BY keys; one NULL placeholder when there are none), then the stored columns. Keys carry the collation of the expression. A term with reversed NULL placement adds an `IS NULL` key before its value key.
3. Stored columns (`PlanStoredColumns`) are every maximal window-free subexpression of the result and ORDER BY, every non-literal argument and every FILTER condition, all evaluated during the source scan. Literal arguments stay in registers (`ArgumentSlots` encodes a register as its complement).
4. Scan the source into the sorter, sort, then per sorted row: `WindowRow` (partition and peer bounds), one `WindowFrame` per distinct frame, one `WindowAggregate` or `WindowValue` per function, then the result expressions, which read window results and stored columns through `CompileContext.HavingResultExprMap`.
5. Frame offsets are evaluated once, after the first sorted row is known to exist, and checked by `WindowFrameOffset` with SQLite's messages.
6. With an outer ORDER BY the rows go through a second sorter; its keys are compiled from the same map.

Frames follow SQLite: ROWS offsets count rows, GROUPS offsets count peer groups, RANGE offsets are added to the single numeric ORDER BY key (text and blob keys are compared unchanged, a NULL key's frame is its peers), DESC flips the direction, and a frame that ends before it starts is empty. EXCLUDE removes the current row, its peer group or its ties from the frame. Ranking functions, LAG and LEAD ignore the frame.

The bounded-rows SUM path (`Opcode.MovingSumRowsResult`, `VdbeExecutor.MovingWindows.cs`) keeps a `SumAccumulator` in `MovingSumRowsRuntimeState` and removes leaving rows with `RemoveInteger`/`RemoveReal` in the same order as `WindowAggregate`, so both paths agree to the last bit and overflow raises "integer overflow" (`SetSumResult`). It declines columns with an ADD COLUMN default. The running path declines TOTAL and declines SUM unless the argument is NOT NULL or the rowid (`WindowArgumentNeverNull`).

## Invariants

- The general path supports one (PARTITION BY, ORDER BY) pair per SELECT and enforces it; `SplitWindowSpecs` feeds it one pair per level.
- A window function never reaches `ExprCompiler` outside `WindowSelectEmitter`; it raises "misuse of window function" instead of producing NULL.
- `QueryOptimizer` must not move work across a window function: predicates are not pushed into a derived table that computes windows (`CanPushIntoDerived`), and a windowed SELECT is not merged with a derived table that joins (`CollapseSingleDerivedWrappers`).

## Process-wide state

`WindowDictionaryPool` (static `ObjectPool<WindowSpecDictionary>`, max 128) is used by `WindowSpecResolver.Resolve` for named windows; rent and return happen in the same call and `Reset` clears the dictionary.

## Tests

`Sql/WindowFrameSpecificationDifferentialTests.cs` (every frame type with every EXCLUDE, NULL placement, partitions, random frames, errors, views and triggers, fast vs general path), `Sql/WindowFrameDifferentialTests.cs` (peers, partition-bounded frames, value functions, several specs, streaming sums vs the general path), `Sql/WindowDifferentialTests.cs`, `Sql/WindowTests.cs`, `Sql/ArithmeticAndWindowNullDifferentialTests.cs` (NULL-only frames, TOTAL type, fast vs general path), `Execution/SorterAndWindowTests.cs`, `Execution/WindowDictionaryPoolTests.cs` (one end-to-end window test that asserts only the row count), `Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`, `Durability/SemanticDurabilityDifferentialTests.cs`, `Performance/SorterAndPatternPerformanceTests.cs` (windows over a spilled sorter).

## How to change it

- New window fast path: add a `TryCompileStreaming*` method and call it in `TryCompilePhysicalFastPath` before the general path. Reject partitions/frames you do not implement explicitly; reject partial indexes; handle NULLs in ORDER BY keys and ties (peers) for RANGE frames.
- Several specs are handled by `SplitWindowSpecs`, not by the general path. A new shape the general path cannot run in one pass should be added to `NeedsWindowSplit` rather than patched into the sorter pass.
- Test every change against SQLite with: several windows with different specs, `OVER ()`, `OVER (PARTITION BY x)` without ORDER BY, peers (duplicate order keys), and an outer ORDER BY.

## Known issues and risks

- Rows that tie in a ROWS frame's ORDER BY keep insertion order (the sorter is stable). SQLite does the same for a table scan but reads the rows in index order when an index provides the window order, so such frames are only comparable on unique keys.
- `min`/`max` without an incremental inverse rescan the frame for every row when it does not start at UNBOUNDED PRECEDING; so do `group_concat` and the JSON aggregates.
- **Weak test coverage.** `WindowDictionaryPoolTests.SelectCompiler_WindowFunctionQuery_ExecutesCorrectly` runs `SUM(amount) OVER (PARTITION BY year)` but asserts only `rows.Count == 3`.
