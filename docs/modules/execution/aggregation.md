# Aggregation

**Purpose.** Executes aggregate functions in three styles: generic per-register accumulators (`AggStep`/`AggFinal`/`AggValue`/`AggInverse`), an in-memory hash GROUP BY (`GroupAggOpen/Step/Rewind/Load/Next`), and fused whole-table or rowid-join aggregates (`TableAgg`, `RowidJoinSum`, `RowidJoinGroup*`).
**Folder / namespace.** `Execution/Aggregation/*` (`VdbeExecutor.Aggregation.cs`, `VdbeExecutor.GroupAgg.cs`, `AggregateContextPool`, `AggSlot`, `GroupAggSpec`, `TableAggSpec`), `Execution/Operations/VdbeExecutor.FunctionOps.cs` (`ExecuteAggregateStep`, `ExecuteAggregateFinal`, fast paths). Namespace `SatsaviDB.Execution`.
**Depends on / used by.** Functions (`FunctionRegistry.Lookup`, `FuncDef.Step/Final/Inverse`, `SatsaviAggContext`, `BuiltinFunctions.Copy`), `ExecutionMemoryBudget` (`SatsaviConnection.ExecutionMemory`), `AggSlotArrayPool`, `MemArrayPool`. Specs (`GroupAggSpec`, `TableAggSpec`) are built by the compiler and stored in `VdbeOp.P4.P`.

## Generic accumulators
- State: `VdbeExecutor._aggSlots` (array of `AggSlot { Key, Val }` from `AggSlotArrayPool`), `_aggCount`, and `_aggSlotIndex` (a `Dictionary<int,int>` created once 32 slots exist, `AggIndexPromotionThreshold`). The key is the accumulator register (`P3` of `AggStep`, `P1` of `AggFinal`).
- `ExecuteAggregateStep`: resolves `FuncDef` (cached in `op.P4.FuncCache`), finds or rents a `SatsaviAggContext` (`AggregateContextPool.Rent`, `SetAgg`), tries `TryStepAggFast` by `AggFastKind`, else copies args (bitwise) into a frame buffer and calls `Step`.
- `ExecuteAggregateFinal`: tries `TryFinalAggFast`, else `FunctionContext.Reset(registers, result, 0)` (no `Db` passed) and `Final`; then `RemoveAgg` (returns the context to the pool). If no context exists it rents a temporary one so empty-input aggregates still produce a value. `AggValue` runs the same code but keeps the context, so running window sums can read the current value and keep stepping; the finals used with it (`sum`, `total`, `avg`) only read state.
- `AggInverse` (inline in `ExecuteLoop`) calls `FuncDef.Inverse` for sliding windows.
- `AggSkipsBareColumns P1 P2` (inline in `ExecuteLoop`) jumps to `P2` when the accumulator in `P1` does not exist
  or its last step set `SatsaviAggContext.SkipBareColumnLoad`. `min`/`max` set the flag in every step path
  (`AggregateFunctions.AggMinMaxStep`, `CollatedMinMaxStep`, `TryStepFastNumericMinMax`) the way SQLite's
  `minmaxStep` calls `sqlite3SkipAccumulatorLoad`; `Reset` clears it. Used for bare columns
  ([../planning/aggregation.md](../planning/aggregation.md)).
- Cleared by `ClearAggState` on `Halt` (in `Step`'s `finally`), on every new execution and reset (`ReleaseExecutionState`), after a non-NoMem exception, and on pool return (`CleanupForReuse`).

## Hash GROUP BY (`GroupAgg*`)
- One `GroupAggState` per `GroupAggSpec.StateId` in `VdbeExecutor._groupAggStates`. It holds `Buckets` (`Dictionary<RowFingerprint, GroupAggEntry>` with a `CollisionNext` chain), `IntegerBuckets` (single integer key fast path), `Entries` (insertion order) and the memory budget.
- `StepGroupAggCore`: fingerprints the key registers (`MakeRowFingerprint`, two 64-bit hashes plus count), compares keys exactly (`GroupAggKeysEqual`) along the chain, and on a new group reserves budget (`EstimateGroupEntryBytes`), rents an entry, deep-copies keys with `BuiltinFunctions.Copy`, and rents one `SatsaviAggContext` per function.
- Aggregates use `TryStepFusedGroupAgg` (shapes `CountSumDerivedAvg`, `CountAvgMinMaxSum`), `TryStepGroupAggFast` (`GroupAggFastKind`: count, sum, avg, min, max), or the generic `FuncDef.Step`.
- `TryStepDirectSingleIntegerGroupAgg` reads key and argument columns straight from `spec.DirectCursor` when the compiler sets it.
- Output: `GroupAggRewind` → `GroupAggLoad` (copies keys with `BuiltinFunctions.Copy`, computes derived AVG from the source `sum` accumulator (`SetAverageResult`), runs `Final` with `Db`) → `GroupAggNext`. Groups come out in first-seen order.
- `OpenGroupAgg` clears an existing state for the same id (so re-execution starts empty).

## Fused table and join aggregates
- `TableAgg` (`ExecuteTableAgg`): scans one cursor and steps a fixed set of aggregates. Fast variants: `TryExecuteFilteredInt64Count`, `TryExecuteFusedInt64TableAgg` (single integer column, via `TryReadInt64ColumnFast`).
- `RowidJoinSum` / `RowidJoinGroupLabelCountSum` (`P4.Ai` spec arrays of 6 / 8 ints): nested loop over an outer cursor probing an inner table by rowid, using `RowidExistsWithCache`, `PositionRowid` and an optional small rowid bitmap (`TryBuildSmallRowidSet`, stored on the inner `VdbeCursor`). Group results are kept in `_rowidJoinGroupResultStates` and read with `RowidJoinGroupRewind/Load/Next`.

## Invariants
- Group keys and loaded result keys are deep copies (`BuiltinFunctions.Copy` allocates a new `byte[]`), so groups never alias registers or pooled buffers.
- `ClearGroupAggState` releases keys and min/max `Best` values, resets contexts, returns entries, and releases the reserved budget.
- Entries whose key or context arrays exceed 32 elements are not pooled (`MaxRetainedGroupAggBufferLength`); states with capacity over 1024 are not pooled.

## Process-wide state
| Field | Holds | Cleared / reset | Crosses connections |
|---|---|---|---|
| `AggregateContextPool.Pool` (static `ConcurrentStack`, max 512) | `SatsaviAggContext` | `Reset()` on rent and return; `Clear()` | Yes; reset before reuse. `UserData` is reset by `SatsaviAggContext.Reset` (Functions area; Unverified that every aggregate's `UserData` is fully cleared) |
| `VdbeExecutor.s_groupAggEntryPool` (static stack, 2048, lock) | `GroupAggEntry` with key `Mem[]` and context arrays | Keys `Release`d and cleared before return | Yes; cleared first |
| `VdbeExecutor.s_groupAggStatePool` (static stack, 64, lock) | `GroupAggState` | Cleared before return | Yes; cleared first |
| `s_rowidJoinGroupDictionaryPool`, `s_rowidJoinLabelCachePool`, `s_rowidJoinGroupStatePool` (static `ObjectPool`) | rowid-join helpers | `IPoolable.Reset` | Yes; reset first |
| `s_groupAggContextArrayPool` = `ArrayPool<SatsaviAggContext>.Shared` | context arrays | `Array.Clear` before return | Yes |

## Tests
`tests/SatsaviDB.Tests/Execution/SorterAndWindowTests.cs` (GROUP BY sum/count/avg/multi-key/HAVING and fast paths), `AggSlotPoolTests.cs`, `WindowDictionaryPoolTests.cs`; SQL suites in `tests/SatsaviDB.Tests/Sql/*`.

## How to change it
- New fast aggregate: add a `GroupAggFastKind` / `SatsaviAggFastKind`, handle it in `TryStepGroupAggFast` / `TryLoadGroupAggFast` (and `TryStepAggFast` / `TryFinalAggFast` for the generic path), and keep NULL semantics identical to the `FuncDef` implementation.
- New per-statement aggregate state: put it on `VdbeExecutor`, clean it in `CleanupForReuse` and in the `Halt` branch of `Step`'s `finally`.

## Known issues and risks
1. Fixed: `Step` (Init branch) used to set only `_aggCount = 0`, so after a failed or reset run the stale `_aggSlotIndex` (32 or more accumulators) returned the previous run's contexts. See [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md#known-issues-and-risks).
2. `ExecuteAggregateFinal` calls `FunctionContext.Reset(registers, resultRegister, 0)` without the connection, so `SatsaviContext.Db` is `null` inside `Final` on this path, whereas `LoadGroupAgg` passes `_v.Db`.
3. `GroupAggFuncSpec.ResolvedFunction` is written lazily at run time on a spec object shared by all clones of a cached plan; the value is deterministic.
