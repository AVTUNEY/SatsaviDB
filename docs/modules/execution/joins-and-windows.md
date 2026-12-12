# Joins and windows

**Purpose.** Run-time support for hash joins, nested-loop join fast paths, the window operators that run over a sorted partition, and two fused window-function operators (moving SUM over ROWS frames, and LAG/LEAD differences).
**Folder / namespace.** `Execution/Joins/*` (`HashJoinTable`, `HashJoinTablePool`, `HashJoinSpec`, `RowData`, `VdbeExecutor.HashJoinOps.cs`), `Execution/Cursors/VdbeExecutor.JoinFastPathOps.cs`, `Execution/Cursors/VdbeExecutor.RowidFastPathOps.cs`, `Execution/Windows/*` (`VdbeExecutor.WindowOps.cs`, `WindowOperatorSpecs.cs`, `VdbeExecutor.MovingWindows.cs`, `MovingSumRowsSpec`, `LagLeadDiffRowsSpec`). Namespace `SatsaviDB.Execution`.
**Depends on / used by.** Emitted by `PhysicalSelectCompiler` (hash join: `PhysicalSelectCompiler.cs`, `PhysicalSelectCompiler.GroupedAggregateStartup.cs`). Uses `ExecutionMemoryBudget`, cursor column readers from the record codec.

## Hash join

| Opcode | Handler | Effect |
|---|---|---|
| `BuildHashTable` | `ExecuteBuildHashTable` | `P4.P` is a `HashJoinSpec`; if `ExecutionFrame.HashTables` has no table with `HashTableId`, rent one from the static pool sized by `EstimatedRows` and attach the memory budget |
| `AddRowToHashTable` | `ExecuteAddRowToHashTable` | Hash register `P3` (`HashJoinTable.HashMem`), store `RowData { Cursor = P2, RowId }` where rowid is the B-tree key, `EphReadIdx + 1`, FTS or R-tree rowid |
| `ProbeHashTable` | `ExecuteProbeHashTable` | Write the first matching rowid for hash of register `P2` into `P3`, or 0 |
| `NextHashMatch` | `ExecuteNextHashMatch` | Write the next rowid in the bucket into `P2`, or 0 |

- Buckets are keyed by the 64-bit hash only (`Dictionary<ulong, BucketState>` plus `_next` chain). The table stores rowids, not key values; the program must re-seek the inner row and re-check the join predicate. Unverified: that every emitted program re-checks the key after `ProbeHashTable`.
- Rows (`RowData[]`) and chains (`int[]`) come from `ArrayPool<T>.Shared`; `RowData.Values` (unused by the ops above, `Values = null`) would come from `ArrayPool<object?>.Shared`.
- Outer-join bookkeeping (`IsOuterJoin`, `MatchedRows`, `GetUnmatchedRows`) exists on `HashJoinTable`, but `Opcode.GetUnmatchedOuterRow` has no handler in `ExecuteLoop`; `OpcodeCatalog` marks it Unsupported, so `VdbeInvariantValidator` rejects a program that contains it.
- `HashJoinTablePool.Return` calls `HashJoinTable.Clear` (releases values, buckets, budget, match cursor, matched set) before pooling.
- Cleanup: `CleanupHashTables` on `Halt` (`VdbeExecutor.Step` `finally`), at the start of every execution, on `Reset`, after an exception (`ReleaseExecutionState`) and in `CleanupForReuse`.

## Join fast paths
These peepholes recognise fixed op sequences after a seek and produce the row directly (see [opcodes.md](opcodes.md#peephole-fast-paths)):
- `TryReturnMaterializedCoveredJoinResult`: inner cursor over a materialised index (`IndexData.Entries`), shape `Column/FastColumn, ResultRow2, Next(inner), Next(outer)`. Result row aliases `IndexEntry.Keys` (`ShallowCopy`).
- `TryReturnRowidLookupJoinResult`: shape `SCopy, Column/FastColumn(inner), ResultRow(2), Next(outer)` after a rowid lookup; reads the inner column through the per-cursor rowid column cache (`TryReadCachedJoinColumn`, 64 slots, keyed by rowid, column fixed per cache).
- `TryReturnSimpleRowidSeekResult`, `TryReturnIndexTableResult3` (`RowidFastPathOps.cs`).
- Rowid-join aggregates (`RowidJoinSum`, `RowidJoinGroupLabelCountSum`) are documented in [aggregation.md](aggregation.md#fused-table-and-join-aggregates).

## Window operators
All read the sorter on cursor `P1` by sorted index (`SortedRow`) and keep their state in registers the compiler allocates, so a statement restart needs no extra cleanup. `P4.P` holds an immutable spec.

| Opcode | Spec | Behaviour |
|---|---|---|
| `WindowRow` | `WindowRowSpec` | Writes the block `WindowRowRegisters` at `P3`: sorted row index, first and last row of the partition, first and last peer, peer-group ordinal. Partition and peer ends are found once, by scanning forward with the sorter's collations. Peers are tracked only when a function or frame reads them (`TracksPeers`) |
| `WindowFrame` | `WindowFrameSpec` | Writes the block `WindowFrameRegisters` at `P3`: first and last frame row and the excluded rows. GROUPS bounds advance two pointers over the peer groups; RANGE offset bounds are binary searches on the last sort key |
| `WindowFrameOffset` | none | Checks the offset in register `P1` (`P2` = ending bound, `P3` = RANGE) |
| `WindowAggregate` | `WindowAggregateSpec` | Moves accumulator `P3` to the current frame and writes the value to `P2`. Leaving rows are removed with `FuncDef.Inverse` before entering rows are stepped (after, when the frame starts FOLLOWING), as SQLite does; functions without an inverse are recomputed unless the frame starts at the partition; any EXCLUDE clause recomputes. An unchanged frame keeps the previous value |
| `WindowValue` | `WindowValueSpec` | Ranking functions, NTILE, LAG/LEAD, FIRST/LAST/NTH_VALUE into `P2` |

## Fused window operators
| Opcode | Spec (`P4.P`) | Behaviour |
|---|---|---|
| `MovingSumRowsResult` | `MovingSumRowsSpec` (`LeadCursor`, `TrailCursor`, `AmountColumn`, `Preceding`, `Following`, `LimitReg`, `RowidResultIndex`, `SumResultIndex`, `StateReg`) | `ExecuteMovingSumRowsResult` keeps a ring buffer (`MovingSumRowsRuntimeState`, capacity `Preceding + Following + 1`) in `VdbeCursor.PVCur` of cursor `P1`, reads ahead with `TryReadInt64ColumnFast`, emits `(rowid, sum)` into `PResultRow`, decrements `LimitReg`, and sets `_v.Pc = pc` so the next `Step` re-enters the same op |
| `LagLeadDiffRowsResult` | `LagLeadDiffRowsSpec` | `ExecuteLagLeadDiffRowsResult` with `LagLeadDiffRowsRuntimeState`; emits rowid and lag/lead differences |

When the operator returns `Done`, `ExecuteLoop` jumps to `P3` (or the next op). Runtime state is (re)created when register `StateReg` is 0 or `PVCur` is not the expected type; it is dropped by `VdbeCursor.ResetTransientState` (`PVCur = null`).

## Invariants
- Hash tables are per statement execution (`ExecutionFrame.HashTables`, keyed by `HashJoinSpec.HashTableId`) and must be released through `HashJoinTablePool.Return`.
- A spilled sorter decodes every row into one reused buffer (`SorterState.ReusesRowBuffer`): window operators deep-copy any value they keep across another row read (`CopySortedValue`, `LastRowWithSameKeys`).
- Fused window state is per cursor (`PVCur`) and must not be shared between cursors.

## Process-wide state
| Field | Holds | Cleared | Crosses connections |
|---|---|---|---|
| `VdbeExecutor.s_hashTablePool` (`HashJoinTablePool`, max 50, lock) | `HashJoinTable` objects with pooled row/chain arrays | `Clear()` on return | Yes; tables are cleared first. Rowids only, no row bytes |
| `HashJoinTable.s_rowPool`, `s_indexPool`, `s_valuesPool` (`ArrayPool<T>.Shared`) | arrays | values cleared on return | Yes |

## Tests
`tests/SatsaviDB.Tests/Execution/HashJoinTests.cs`, `SorterAndWindowTests.cs`, `WindowDictionaryPoolTests.cs`; `tests/SatsaviDB.Tests/Sql/JoinTests.cs`, `Compiler/SelectPipelineTests.cs`.

## How to change it
- New join operator state: store it in `ExecutionFrame` keyed by a compiler-assigned id, clean it in `CleanupHashTables` (or a sibling called from both `Step`'s `Halt` branch and `CleanupForReuse`), and decide whether `ResetProgram` must clear it.
- New fused window op: keep its state on a cursor's `PVCur` (disposable if it holds resources, since `ResetTransientState` disposes `IDisposable` `PVCur`), and return `StepResult.Row` with `_v.Pc` set to the op to resume.

## Known issues and risks
1. Rowid 0 is indistinguishable from "no match": `ProbeFirst` / `ProbeNext` return 0 when there is no (further) match, and `ExecuteProbeHashTable` stores that value directly. Unverified: whether generated code treats 0 as end-of-matches (if so, inner rows with rowid 0 never join).
2. `ExecuteBuildHashTable` skips building when a table with the same id already exists. Hash tables are released whenever an execution starts or is reset, so a re-executed statement never sees the previous run's rows.
3. Outer hash joins: `GetUnmatchedOuterRow` is declared but unimplemented; it is marked Unsupported so it fails validation instead of reaching the `default` "Unimplemented opcode" branch at run time.
