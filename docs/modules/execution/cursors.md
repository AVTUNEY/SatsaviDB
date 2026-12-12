# Cursors

**Purpose.** A `VdbeCursor` is the executor's handle on one row source: a B-tree table or index, an ephemeral row list, a sorter, a pseudo row, a materialised index (`IndexInfo.Entries`), or an FTS5 / R-tree / fts5vocab / table-function source. This doc covers opening, seeking, scanning, column reads and the per-cursor caches.
**Folder / namespace.** `Execution/Core/VdbeTypes.cs` (`VdbeCursor`, `CursorType`, `RowidPayloadHeader`, `VdbeCursorArrayPool`), `Execution/Cursors/*`, namespace `SatsaviDB.Execution`.
**Depends on / used by.** Storage: `BTree.OpenCursor`, `BtCursor` (`TableMoveto`, `Next`, `Payload`, `PayloadPrefix`, `IntegerKey`), `BtCursorPool`, `PersistentIndexStore` (native index seeks, `LoadBounded`). Schema: `IndexInfo`, `IndexEntry`, `TableInfo` (FTS / R-tree). Used by almost every query program.

## Key types
| Type / file | Role |
|---|---|
| `VdbeCursor` (`Core/VdbeTypes.cs`) | All cursor state in one class; one object per cursor slot in `Vdbe.ApCsr` |
| `VdbeExecutor.CursorOpenOps.cs` | `ExecuteBtreeCursorOpen` (`OpenRead`/`OpenWrite`), `ExecuteEphemeralCursorOpen`, `ExecuteIndexCursorOpen` (`OpenIndex`), `Close`, `NewRowid`, `OpenDup`, `OpenPseudo`, `ReopenIdx` |
| `VdbeExecutor.CursorScanOps.cs` | `Rewind`, `Next`, `Prev`, `Last` for every cursor kind |
| `VdbeExecutor.TableSeekOps.cs` | `NotExists`, `SeekRowid`, `Found`/`NotFound`, `Rowid`, `NullRow`, `DeferredSeek`/`FinishSeek` |
| `VdbeExecutor.IndexSeekOps.cs` | `SeekGE/GT/LE/LT`, `IdxGE/GT/LE/LT`, `IFindKey`, `IdxConflict`, index count range, `IdxRowid` |
| `VdbeExecutor.ColumnOps.cs` | `Column` for every cursor kind |
| `VdbeExecutor.RowidCacheOps.cs` | rowid-exists cache, rowid payload cache, payload header cache |
| `VdbeExecutor.RowidFastPathOps.cs`, `JoinFastPathOps.cs` | Fused seek+result and join peepholes |
| `VdbeExecutor.CursorUtilityOps.cs` | `InvalidateCursorRowCache`, persistent-index helpers, `RowData`, `Offset` |

## Cursor kinds (how the code tells them apart)
Handlers test fields in a fixed order rather than switching on `ECurType`: `PVCur is JsonTableCursorState`, `FtsTable != null`, `RTreeTable != null`, `Fts5VocabRows != null`, `UsesNativePersistentIndex(cur)`, `IndexData != null` (materialised index), `IsEphemeral && EphRows != null`, finally `PBtCursor`. `ECurType` is `Sorter` for sorter cursors (`ExecuteSorterOpen`).

## Invariants
- `Column` with `P4Type.Mem` carries the column's constant DEFAULT. When the current B-tree record has fewer fields than `P2 + 1` (a row written before `ALTER TABLE ADD COLUMN`), `ExecuteColumn` copies that value into `P3` (`SetMissingFieldValue`); a stored NULL stays NULL. The one-column `ResultRow` shortcut, `TryGetSimpleRowidSeekResultShape` and `TryReturnRowidLookupJoinResult` skip such ops because they read missing fields as NULL. Emitted only by `ExprCompiler.EmitTableColumnRead`.
- A cursor's current row bytes are `ARow`; `AType`/`AOffset`/`NField` describe its header; `CacheStatus == Vdbe.CacheCtr` means the header (and `ARow` if set) belong to the current row (`TryReadColumnFast`, `ExecuteColumn`).
- Every movement of a B-tree cursor calls `InvalidateCursorRowCache` (`ARow = null`, `CacheStatus = uint.MaxValue`, clears cached payload rowid and persistent-index flags) and, in `ExecuteNext`, `_v.CacheCtr++`.
- `ARowBuf` is the cursor-owned buffer for payloads read in `ExecuteColumn`; `ARow` may instead point at an ephemeral row, a rowid payload cache entry, or `ARowBuf`.
- `ExecuteBtreeCursorOpen` and `ExecuteIndexCursorOpen` go through `OpenOrRewindBtreeCursor`. It rewinds the existing `PBtCursor` (`BTree.MoveToRootPub`) only when it belongs to the same `BTree`, root page, write flag and `KeyInfo`, is not faulted, and the B-tree's `Pager.ContentVersion` equals `BtCursorContentVersion` recorded when the cursor was opened. Otherwise it closes the old cursor into `Vdbe.CursorPool` and opens a new one. A `BtCursor` kept across a statement reset therefore never walks pages that changed after it was positioned.
- After a nested statement (trigger body, foreign-key action) every B-tree cursor of the program is invalidated
  (`InvalidateCursorsAfterNestedStatement`), because the nested write may have moved cells on its page. Code emitted
  after `VCallStmt` must re-seek before it reads. `BTree.MoveToRoot` also drops the cursor's cached cell
  (`HasCachedCellInfo`); keeping it made a re-sought cursor decode the old cell and return NULLs or skip the row
  (`Sql/ReplaceAndBeforeUpdateDifferentialTests.cs`).
- For `schema.table` names, `ResolveCursorBtree` picks `SatsaviConnection.GetAttachedBtree(schemaPrefix)` instead of `Vdbe.Btree`; the same open/rewind rule applies, so the cursor it replaces is closed.
- `OpenIndex` uses the materialised `IndexInfo.Entries` (`UseMaterializedIndex`) only when the connection is not in a write transaction and `IndexInfo.StorageCurrent` is true; otherwise it seeks the persistent index B-tree natively. `ExecuteSeekGreaterOrEqual` switches to `PersistentIndexStore.LoadBounded` after 32 two-column integer seeks.
- `NewRowid` on a table b-tree takes the connection's next-rowid cache (`SatsaviConnection.TryGetCachedNextRowid`),
  or reads `Last`. Allocating does not advance the cache, so a row that is then ignored leaves no gap. It records the value in `AllocatedRowid`; `Insert`
  advances the cache only for that rowid and drops it (`InvalidateRowidCache`) for any other, so an explicit rowid
  never seeds the cache below the table's maximum (it used to, and later `NewRowid`s overwrote existing rows). When
  the largest rowid is 2^63-1 it tries 100 random rowids in 1..2^62 like SQLite (`TryChooseUnusedRowid`) and then
  fails with `SQLITE_FULL` "database or disk is full"; a cached value that wrapped to `long.MinValue` is ignored.
- `ExecuteCursorClose` calls `ResetTransientState`, which closes the B-tree cursor, releases sorter / ephemeral / FTS / R-tree state and clears caches (field list in [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md#vdbecursor-resettransientstate)).

- A row served from the rowid payload cache leaves the B-tree cursor where it was. Until that cursor moves, its row is the
  cached one (`VdbeCursor.HoldsCurrentRow`), whatever happens to `CacheCtr`; reading the B-tree position instead returned
  another row's columns in nested joins.

## Per-cursor caches

| Cache | Fields | Filled by | Valid while | Cleared by |
|---|---|---|---|---|
| Row header | `ARow`, `AType`, `AOffset`, `NField`, `CacheStatus` | `ParseRowHeader`, `TryCacheRecordHeader` | `CacheStatus == CacheCtr` | `InvalidateCursorRowCache`, `ResetTransientState` |
| Rowid exists (64 slots) | `RowidExistsCacheKeys/Values` | `NotExists` with `P5 & NotExistsExistsOnly` | open-time check below | `ClearRowidExistsCaches(rootPage)` on writes |
| Rowid payload (512 slots, rows up to 4096 bytes) | `RowidPayloadCacheKeys/Rows/Headers` | `NotExists` with `NotExistsPayloadCache` or `...OnRepeat` | open-time check below | `InvalidateRowidPayloadCache(rootPage, rowid)` from `Insert`/`Delete` paths (`DmlOps`, `RecordOps`) in **this** program only |
| Rowid column (64 slots) | `RowidColumnCacheKeys/Values/Valid/Column` | join fast path `TryReadCachedJoinColumn` | same | `ClearRowidColumnCache`, `InvalidateRowidColumnCache` |
| Small rowid set | `SmallRowidSet*` | `TryBuildSmallRowidSet` (rowid-join aggregates) | same | open-time check, `ClearRowidExistsCaches` |

**Open-time check.** `ExecuteBtreeCursorOpen` keeps the exists / payload / column / small-set caches only when the op is `OpenRead`, `cur.PgnoRoot == rootPage`, `cur.IsTable == isTable`, the cursor reads the same `BTree` as when the caches were filled (`ReadCacheBtree`, main or attached via `ResolveCursorBtree`), and that B-tree's `Pager.ContentVersion` still equals `ReadCacheDataVersion`. Otherwise it clears them. Both are then set from the current B-tree.

`Pager.ContentVersion` moves whenever the bytes the pager can return for any page may have changed: every `Pager.Write` (each B-tree modification calls it), rollback and savepoint rollback, `TruncateImage`, `MovePage`, `ClearCache` (a new WAL snapshot from another connection), WAL page invalidation, and every rollback-journal `SharedLock` (the pager re-reads pages per transaction in that mode). An in-memory database and an unchanged WAL snapshot keep the version, so a re-executed statement keeps its caches across executions only when nothing could have changed the data.

## Ephemeral cursors
`OpenEphemeral` → `ExecuteEphemeralCursorOpen`: rents an `EphemeralRowList`, wraps it in a ref-counted `EphemeralCursorStore` (`VdbeCursor.EphRows` setter), attaches the connection's `ExecutionMemoryBudget`. Rows are serialised records; `LoadEphemeralRow` points `ARow` at the list entry or copies from the arena into `ARowBuf`. `OpenDup` shares the store through `ShareEphemeralRowsFrom` (`AddReference`). Ephemeral rowids are `index + 1`. Rows can arrive on demand: `SubQueryEval` with `SubqueryRowsOnDemand` stores the running statement in `EphemeralCursorStore.PendingRows` (its own cache key per cursor), `HasEphemeralRow` steps it just far enough, and `EphRowCount`/`EphRows` read the rest first. `Release` clears `PendingRows` and `Queue` before the store returns to the pool.

## Process-wide state
None owned by this folder. Cursors use `Vdbe.CursorPool` (`BtCursorPool`, per template) and `VdbeCursorArrayPool` (per template); ephemeral storage uses the static pools listed in [memory-and-records.md](memory-and-records.md#process-wide-state-memory-and-records).

## Tests
`tests/SatsaviDB.Tests/Execution/ExecutionFrameTests.cs` (`ResetPreservesCursorPayloadCacheInvalidationState`), `VdbeHotPathTests.cs`, `EphemeralCursorStoreTests.cs`; SQL suites `tests/SatsaviDB.Tests/Sql/QueryTests.cs`, `JoinTests.cs`, `CoreGapProbeTests.cs`; `Compiler/QueryOptimizationTests.cs`.

## How to change it
- New cursor field: add it to `VdbeCursor`, decide whether movement (`InvalidateCursorRowCache`), reopen (`ExecuteBtreeCursorOpen`) and release (`ResetTransientState`) must clear it.
- New cache keyed by rowid: include the table root page, the source `BTree` and its `Pager.ContentVersion` in its validity check, and invalidate it from every write path of the program that filled it.
- Any fast path that bypasses `ExecuteColumn` must respect `CacheStatus` and `NullRow`.

## Known issues and risks
1. **Fixed: payload cache served stale rows to a re-executed statement.** Validity used `SatsaviConnection.DataChangeVersion`, which moved only for INSERT/UPDATE/DELETE text run through `SatsaviCommand` on the same connection; writes by another connection, by statements starting with `WITH`, `REPLACE` or a comment, or by triggers and scripts did not invalidate (`ExecutionStateReuseTests.ReexecutedJoin_*`). It now uses the pager content version above. Within one execution the caches still rely on the targeted invalidation (`InvalidateRowidPayloadCache`, `ClearRowidExistsCaches`) done by this program's own writes; a trigger body writing the same table during the execution is not covered (Unverified whether any plan caches rows of a table that its own trigger modifies).
2. **Fixed: cursor reuse ignored the owning B-tree and page changes.** The reuse check compared only root page and write flag, so a statement whose `Vdbe.Btree` changed kept reading the old B-tree, a prepared join re-executed after `INSERT OR REPLACE` of the same rowid read the replaced cell through the rewound cursor and returned NULL, and the attached-database branch replaced `PBtCursor` without closing it, leaving one open cursor per execution on the attached B-tree (`ExecutionStateReuseTests`). `ExecuteOpenDuplicate` still shares one `PBtCursor` between two cursor slots, so both close it into the pool (Unverified whether the compiler emits `OpenDup` for B-tree cursors).
3. **Fixed: header cache could corrupt payload headers.** See [memory-and-records.md](memory-and-records.md#known-issues-and-risks) item 4.
4. `TryReadColumnFromCachedOffsets` reads from `ARow` whenever it is non-null and long enough; correctness relies on every movement path clearing `ARow` or bumping `CacheCtr`. `Vdbe.CacheCtr` is reset to 0 by `CloneTemplate` but not by `ResetProgram`.
