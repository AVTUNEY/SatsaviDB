# Statement lifecycle and pooling

**Purpose.** Describes how a `SatsaviStatement` is created, rented, bound, stepped, reset and returned, and lists exactly which state is cleared and which survives a Return then Rent cycle.
**Folder / namespace.** `src/SatsaviDB/Execution/Core/VdbeApi.cs` (`SatsaviStatement`, `TextDecodeCache`, `BoxedInt64Cache`), `Core/VdbeExecutor.Lifecycle.cs`, `Core/ExecutionFrame.cs`, `Core/VdbeTypes.cs` (`Vdbe`, `VdbeCursor`, `VdbeObjectPool`, `VdbeCursorArrayPool`), `src/SatsaviDB/Infrastructure/Memory/StatementPool.cs`.
**Depends on / used by.** Used by `SatsaviConnection.Preparation.cs` (`Prepare`, `PrepareWithPlanCache`, `CompileStatement`, `RentCachedStatement`), `SatsaviCommand` (`_compiled`, `ReleaseCompiled`), `SatsaviDataReader` (`_stmt`).

## Object graph

```
SatsaviStatement ── _v ──────────────► Vdbe (program instance: AOp, AMem, AVar, ApCsr, PResultRow, Db, Btree)
      │                                   ▲
      └── _exec: VdbeExecutor ── _v ──────┘
                   └── _frame: ExecutionFrame ── Program ──► same Vdbe
```
`SatsaviStatement`, its `VdbeExecutor` and `ExecutionFrame` stay together for life. Only the `Vdbe` is swapped by `Rebind`.

## Where statements come from

| Path | Code | Vdbe kind |
|---|---|---|
| Plan cache miss, or plan cache disabled, or mutation SQL, or trigger row context active | `SatsaviConnection.CompileStatement` → `SqlCompilationPipeline.Compile` → `new SatsaviStatement(vdbe)`; then sets `Vdbe.Btree` and `Vdbe.Db` | Freshly compiled, `OwnerObjectPool == null` |
| Plan cache hit | `QueryPlanCache.TryGetPlan` returns `cached.Vdbe.CloneTemplate()`; `RentCachedStatement` → `StatementPool.Rent` | Clone, `OwnerObjectPool == template.CloneObjectPool` |
| Exact-SQL fast path | `_lastExactSelectTemplate.CloneTemplate()` → `RentCachedStatement` | Clone |
| Nested subquery | `VdbeExecutor.GetOrPrepareStatement` → `SatsaviConnection.GetOrPrepareSubquery` → `CompileStatement` | Fresh; kept in `ExecutionFrame.PreparedStatements`, disposed (not pooled) by `CleanupForReuse` |
| EXPLAIN | `PhysicalSelectCompiler.CompileExplain` → `new SatsaviStatement` | Fresh |

`QueryPlanCache` is per connection (`SatsaviConnection._queryPlanCache`). The process-wide plan cache was removed (ADR-0010).

`Vdbe.CloneTemplate` shares `AOp`, `AColName`, `PProgram`, `SortMetadata` and the template's pools (`RegPool`, `CursorPool`, `CursorArrayPool`, `CloneObjectPool`) with every clone. Clones of one template therefore share the compiled op array, including runtime writes such as `op.P4.FuncCache` and `op.P4.Blob` (`ExecuteString`).

## Lifecycle

1. **Prepare / rent.** `RentCachedStatement` sets on the clone: `Btree`, `Db`, `Pc = 0`, `Rc = 0`, `NChange = 0`, `EVdbeState = Init`, `ZErrMsg = null`, then `StatementPool.Rent(vdbe)`.
2. **Rent.** `StatementPool.Rent` takes the `[ThreadStatic] _threadStatement` if set, else pops the shared `_pool` (under `_lock`), else `new SatsaviStatement(vdbe)`. A reused statement gets `Rebind(vdbe)`.
3. **Bind.** `Bind*` write `Vdbe.AVar[index - 1]`; out-of-range indexes are ignored silently (`TryVarSlot`). `BindBlob` borrows the caller's array; `BindText` encodes into a rented buffer the slot owns (`Mem.PrepareTextWrite`), which goes back to `ArrayPool<byte>.Shared` when the statement is returned.
4. **Step.** `SatsaviStatement.Step` throws `ObjectDisposedException` when `_disposed`; otherwise `VdbeExecutor.Step`.
5. **Reset.** `SatsaviStatement.Reset` → `EndReadTransactionIfNeeded` → `VdbeExecutor.ResetExecution` (`ExecutionFrame.ResetProgram`) → `SatsaviConnection.Changes = 0`. Reset, `Bind*`, `Column*`, `ColumnCount`, `ColumnName`, `Vdbe`/`InternalVdbe` and the error/changes properties all throw `ObjectDisposedException` on a returned or disposed statement (private `Live` accessor).
6. **Return.** `SatsaviCommand.ReleaseCompiled` (called from `Prepare`, `CommandText`/`Connection` setters, `EnsureCompiled` after a schema change, and `ClearState` on dispose) → `StatementPool.Return` → `PrepareForPoolStorage` → slot or stack. When the stack holds 32 (`MaxPoolSize`) the statement is disposed.
7. **Dispose.** `SatsaviStatement.Dispose` → `ReleaseResources` once (`_disposed` guard).

`EndReadTransactionIfNeeded` does nothing when the connection is in an explicit transaction; otherwise it commits a read transaction (`TxnState() == Read`) and calls `BTree.ReleaseIdleReadSnapshot`.

## What PrepareForPoolStorage and Rebind do

`PrepareForPoolStorage` (and `Dispose`): if not disposed, `ReleaseResources` (= `EndReadTransactionIfNeeded` + `VdbeExecutor.ReleaseStatementResources`), then `_disposed = true` and `Detach`, which points `_v`, `VdbeExecutor._v` and `ExecutionFrame.Program` at the empty, halted `Vdbe.Detached`. A returned statement holds no reference to the program it ran.
`ReleaseStatementResources` = `CleanupForReuse` + `ExecutionFrame.ReleaseProgramResources`.
`Rebind(v)`: if not disposed, `ReleaseResources`; `_v = v`; `VdbeExecutor.Rebind(v)` (= `CleanupForReuse`, `_v = v`, `ExecutionFrame.Rebind(v)` which calls `ReleaseScratchBuffers`, sets `Program`, `ResetScalarState`); `_disposed = false`.

### SatsaviStatement fields

| Field | On Return (`PrepareForPoolStorage`) | On Rent (`Rebind`) |
|---|---|---|
| `_v` | Set to `Vdbe.Detached` | Replaced |
| `_exec` | Kept (same object) | Kept |
| `_textDecodeCache` | **Kept** (512-slot content-verified string cache) | **Kept** |
| `_disposed` | Set `true` | Set `false` |

### VdbeExecutor fields (`CleanupForReuse`)

| Field | Return | Rent |
|---|---|---|
| `_v` | Set to `Vdbe.Detached` | Replaced |
| `_aggSlots`, `_aggCount`, `_aggSlotIndex` | Cleared (`ClearAggState`; contexts to `AggregateContextPool`) | Cleared again |
| `_groupAggStates` | Cleared; states to static `s_groupAggStatePool` | Cleared again |
| `_rowidJoinGroupResultStates` | Entries cleared; dictionary kept | Same |

### ExecutionFrame fields

| Field | Return | Rent |
|---|---|---|
| `Program` | Set to `Vdbe.Detached` | Replaced |
| `HashTables` | Returned to static `HashJoinTablePool`, cleared | Same |
| `RetainedHashTables`, `PendingRetainedBuilds`, `RetainsBuildStructures` | Tables returned to the pool, cleared, flag and count reset (`CleanupForReuse`) | Same |
| `ScalarSubqueryCache` | Cleared (`BeginExecution`); it owns nothing | Same |
| `PreparedStatements` | Each disposed, cleared | Same |
| `TriggerCommands` | Each `SatsaviCommand` disposed, cleared | Same |
| `FunctionArgumentsBySize`, `OversizedFunctionArguments`, `SearchKeyBuffer` | `Array.Clear` then returned to `MemArrayPool` | Same |
| `Utf8Cache` | `Clear()`; object kept | Same |
| `OnceFlags`, `Permutation`, `LastCompare`, `HasRowidPayloadCaches` | Reset | Reset |
| `FunctionContext` (`SatsaviContext`) | Reset to an empty register array, no connection (`ResetScalarState`) | Same |

### Old Vdbe (`ReleaseProgramResources`)

| State | What happens |
|---|---|
| `AMem[i]`, `AVar[i]` | `Release()` + `ReleaseTransientCollections()`. `Release` drops `Z` whatever the type flags (it returns the buffer only when `Dyn` is set) |
| `ApCsr[i]` | `VdbeCursor.ResetTransientState(CursorPool)` (see below) |
| `PResultRow` | Returned to `MemArrayPool` (cleared), set `null` |
| Register and cursor arrays | Fresh programs (`OwnerObjectPool == null`): returned to the template's `RegPool` (`Array.Clear`) and `CursorArrayPool`. Clones: **kept attached** to the `Vdbe` object. A plan-cache clone returns to its template's object pool anyway, so keeping its fixed-size buffers attached saves three synchronized pool round trips per short command while the arrays stay owned by exactly one clone |
| `EVdbeState` | `Halt` |
| Clone object | `ReturnObjectToPool` → `VdbeObjectPool.Return`, which nulls `Db`, `Btree`, `ApArg`, `PResultRow`, `ZErrMsg`, `PFrame`, `PDelFrame`, `TriggerParams`, `OwnerObjectPool`. It does **not** clear `AMem`, `AVar`, `ApCsr`, `CacheCtr`, `NChange`, `Pc`, `Rc` |

On the next `CloneTemplate` from that pool: scalars are reset, `CacheCtr = 0`, and every `AMem[i]` / `AVar[i]` is replaced by a fresh `Mem` (all fields default, `Flags = Null`). Anything a register still referenced is dropped, not released, so a buffer that escaped `ReleaseProgramResources` can never be returned to a pool twice.

### VdbeCursor (`ResetTransientState`)

Cleared or closed: `PBtCursor` (closed into `BtCursorPool`), `PSorter` (`ReleaseBuffers`), ephemeral store (`ReleaseEphemeralRows`), FTS / R-tree enumerators, `RTreeMatchRowids`, `PVCur` (disposed), all flags, `IndexData`, `PgnoRoot`, `CacheStatus = uint.MaxValue`, `ARow = null`, rowid-exists values, rowid payload cache keys/rows/headers, rowid column cache, `ReadCacheDataVersion = -1`, small rowid set, `PseudoReg`.
**Kept:** `IDb`, `EphReadIdx`, `EphScanEnd`, `ARowBuf` (bytes of the last row read), `AType` / `AOffset` array contents, `RowidExistsCacheKeys` contents (values array zeroed so entries are invalid), allocated cache arrays themselves.

### What Reset (not Return) keeps
`ExecutionFrame.ResetProgram` releases ephemeral rows and resets sorters (only when `HasEphemeralCursors` / `HasSorterCursors`), and calls `ReleaseTransientCollections` on `AMem`. It clears `ScalarSubqueryCache` (through `BeginExecution`, which `Step` also calls on every `Init`). `VdbeExecutor.ResetExecution` first calls `ReleaseExecutionState` (aggregate contexts and index, hash-join tables, group-agg and rowid-join group states, with their memory budget), then resets the executor of every nested statement in `PreparedStatements` (`SatsaviStatement.ResetNestedExecution`, without ending a read transaction). Before that it releases the frame's retained hash build tables. The per-outer-row reset of a nested statement (`SatsaviStatement.ResetForNextEvaluation`, from `GetOrPrepareStatement`) is the same except that it keeps complete retained build tables in its own frame and its nested statements' frames ([joins-and-windows.md](joins-and-windows.md#retained-build-tables-correlated-subqueries)). A nested FROM-subquery that sorted rows used to keep its sorter's memory reservation after the outer statement was reset, so the next operation on the connection failed with "Temporary execution memory was not released by the previous operation". Reset does **not** close B-tree cursors (they are rewound or reopened on the next open, see [cursors.md](cursors.md#invariants)), clear `VdbeCursor` row caches or dispose `PreparedStatements`.

## Process-wide state

| Item | Holds | Key / scope | Cleared by | Crosses connections? |
|---|---|---|---|---|
| `StatementPool._pool` | Up to 32 statements | Process | `StatementPool.Clear` (tests) | Yes, by design; statements are released and detached first |
| `StatementPool._threadStatement` `[ThreadStatic]` | 1 statement per thread | Thread | `Rent`; `Clear` only clears the calling thread's slot | Yes, any connection on that thread |
| `StatementPool` counters | stats | Process | `Clear` resets to 0 even though other threads' slots still hold statements | n/a |
| `TextDecodeCache` (per statement) | byte→string, verified by `SequenceEqual` | Statement | Never | Survives pooling; content-verified, so cannot return wrong text |
| `BoxedInt64Cache.Values` | Boxed longs -1..1024 | Process, immutable | Never | Safe |
| `Vdbe.Detached` | Nothing: empty arrays, halted, no connection or B-tree | Process | Never written | Safe; only returned or disposed statements point at it, and their accessors throw first |
| Template pools (`VdbeObjectPool`, `VdbeRegisterPool`, `VdbeCursorArrayPool`, `BtCursorPool`) | Vdbe clones, arrays, cursors | One template and its clones, inside one connection's plan cache | GC with the template | No, unless a template were shared between connections (not observed) |

Other execution-wide static pools and caches are listed in the "Process-wide state" sections of the other sub-docs.

## Tests
`tests/SatsaviDB.Tests/Execution/StatementPoolTests.cs` (file-backed connection, calls `StatementPool.Clear()` in its constructor), `ExecutionFrameTests.cs` (`ResetPreservesCursorPayloadCacheInvalidationState`, buffer reuse), `PoolingTests.cs`, `QueryPlanCacheTests.cs`.

## How to change it
- Adding a field to `SatsaviStatement`, `VdbeExecutor`, `ExecutionFrame` or `VdbeCursor`: decide which of Reset, Return and Rebind must clear it, and add it to `ResetProgram`, `CleanupForReuse` / `ReleaseProgramResources` or `ResetTransientState` accordingly. Anything holding row bytes, a connection, a `BTree` or a `Mem` with a `Z` reference must be cleared on Return.
- Adding a pooled buffer: define its owner and lifetime first; never leave a `Mem` aliasing it (`Ephem`/`Static`) after it returns to a pool.

## Known issues and risks

1. **Fixed: subquery results reused across executions.** `ExecutionFrame.ScalarSubqueryCache` (uncorrelated scalar subqueries, `SubQueryEval` mode 2 with `P5 = 0`; correlated ones pass `P5` bound arguments and are never cached) is cleared by `BeginExecution`, so each execution re-evaluates. IN subqueries (mode 4) are no longer cached by SQL text; the evaluated `EphemeralStringSet` lives only in the register's `Obj`, which `ReleaseTransientCollections` returns once. The old shared cache returned the same set to the static `EphemeralSetPool` twice on statement return (once from the cache, once from the register), so two later renters could share one set (`ExecutionStateReuseTests`). The cached scalar `Mem` is still a shallow alias of the nested statement's result row; it stays valid because that statement is not stepped again during the execution unless an EXISTS or FROM subquery with identical SQL text resets it (`GetOrPrepareStatement`; Unverified whether the serializer can produce such a pair).
2. **Fixed: stale `_v` after Return.** A returned statement used to keep `_v`, `VdbeExecutor._v` and `ExecutionFrame.Program` on a `Vdbe` already back in `VdbeObjectPool`, and `Reset`/`Column*` did not check `_disposed`. Both are closed now (`ExecutionStateReuseTests.ReturnedStatement_RejectsEveryUseAndNoLongerReachesItsProgram`). `Vdbe.Detached` is process-wide but holds nothing: every path that could write to it first checks `_disposed`.
3. **Fixed: stale `Z` survived pooling.** `Mem.Release` drops `Z` for every type and `CloneTemplate` resets whole registers (`ExecutionStateReuseTests.CloneTemplate_ResetsEveryRegisterFieldOfAReusedClone`).
4. **Fixed: aggregate index survived re-execution.** `Step` reset `_aggCount` but not `_aggSlotIndex`; with 32 or more accumulators `TryGetAgg` returned the previous run's context. `ReleaseExecutionState` now clears both.
5. **Command pooling had no ownership token (fixed).** Commands are no longer pooled; a disposed `SatsaviCommand` stays disposed (ADR-0010, `CommandLifecycleTests`).
6. **Fixed: exceptions left the program in `Run`.** A later `Step` resumed from an older `Pc` with the failed run's aggregate contexts (`ExecutionStateReuseTests.AggregateWithManyAccumulators_StartsFromScratchAfterAFailedExecution`). Disposing a GROUP BY reader early also left the group-agg budget reserved, so the next command on the connection threw "Temporary execution memory was not released" (`ReaderDisposedBeforeTheLastGroup_ReleasesTheGroupingStateForTheNextCommand`). See README "Halting and errors".
