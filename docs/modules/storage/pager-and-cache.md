# Pager and page cache

**Purpose.** `Pager` owns the database file handle, the page cache, file
locks, the transaction state machine, savepoints, and the choice between WAL
and rollback journaling. It is the only component that writes database pages
to the main file during a transaction.

**Folder / namespace.** `src/SatsaviDB/Storage/Pager/` (`Pager.cs`,
`PageCache.cs`, `PagerState.cs`, `IPagerCache.cs`, `PagerCrashInjection.cs`),
namespace `SatsaviDB.Storage`.

**Depends on / used by.** Uses `IVirtualFileSystem`/`IVirtualFile`, `Wal`,
`Bitvec`. Used only through `BtShared.Pager` by `BTree`, and directly by
`SatsaviConnection` for busy timeout and lock-contention metrics.

## Invariants

- **No spill.** `Pager.Open` creates `new PCache()` with `xStress = null`.
  `PCache.MakeDirty` removes a page from the LRU, `PCache.Evict` only
  recycles the LRU head, and pinned pages (`RefCount > 0`) are not on the LRU.
  Therefore dirty or pinned pages are never evicted; if every page is dirty or
  pinned the cache simply grows past `_nMax`. The main file is not written
  until commit.
- **Main-file writers are limited to**: `Pager.WriteDirtyPages` (rollback
  commit), `Pager.ApplyJournalRecords` (rollback and hot-journal recovery),
  `Wal.Checkpoint` (copy-back), and `Pager.BackupTo` (reads only; writes the
  destination).
- **One before-image per page per transaction.** `Pager.Write` calls
  `JournalPage` before setting `PageFlags.Writeable` and `MakeDirty`;
  `JournalPage` skips pages already set in `_pInJournal` (`Bitvec`). See
  [rollback-journal.md](rollback-journal.md).
- **The database size comes from the snapshot.** `Pager.PageCount` in state
  `Open` re-reads it (`ReadDbSize`): the committed size of the WAL snapshot
  when the snapshot has frames, otherwise the file size. Taking the file size
  in WAL mode made `BTree.RefreshReadSnapshot` reset `NPage` to the
  checkpointed size after another connection's commits grew the database, so
  `PRAGMA page_count` and `integrity_check` (no `Transaction` opcode, so
  `LockBtree` never corrected it) used the old size
  (`WalCrossConnectionRefreshTests`).
- **Only `ShrinkImage` makes the database smaller** (`VACUUM`, ADR-0032).
  `AdoptCommittedSize` takes the size of each new WAL snapshot, larger or
  smaller, unless the running transaction already changed pages. A commit
  without `ShrinkImage` writes at least the committed size
  (`WritePagesThroughWal`), because a checkpoint truncates the file to it.
- **Recovered pages are not pinned.** `ApplyJournalRecords` releases each page
  it loads; pinned pages would keep the cache over its limit for good.
- **Page 1 carries the committed size.** Both commit paths stamp `_dbSize`
  into header bytes 28-31 of page 1 if page 1 is dirty (`WriteDirtyPages`,
  `WritePagesThroughWal`).
- **Dirty list is written in page-number order.** `PCache.DirtyList` merge-sorts
  the dirty list by `Pgno` before every commit write.
- **Memory databases keep everything in cache.** For `OpenFlags.Memory` the
  pager never opens a file, sets state `Reader` and lock `Exclusive` up front,
  opens the cache non-purgeable, and uses copy-on-write snapshots
  (`TakeWriteSnapshot` / `RestoreSnapshot`) for rollback instead of a journal.

## Key types

| Type | File | Role |
|------|------|------|
| `Pager` | `Pager.cs` | File, cache, locks, state machine, journal, WAL handle, checkpoint, backup |
| `PagerState` | `PagerState.cs` | `Open`, `Reader`, `Writer_Locked`, `Writer_CacheClean` (unused), `Writer_Dbmod` (unused), `Writer_Finished`, `Error` |
| `JournalMode` | `PagerState.cs` | `Delete`(0) `Persist`(1) `Off`(2) `Truncate`(3) `Memory`(4) `Wal`(5) |
| `PagerFlags` | `PagerState.cs` | Synchronous level (OFF/NORMAL/FULL/EXTRA), `FullFsync`, `CacheSpill` (no effect) |
| `PagerSavepoint` | `PagerState.cs` | Page-count, journal offset, `PageSnapshot` (cache write snapshot) |
| `PgHdr` | `PageCache.cs` | One cached page: data rented from `ArrayPool<byte>.Shared`, flags, refcount, dirty/LRU links, `FileReadEpoch`, `BtPageHelper` |
| `PCache` | `PageCache.cs` | `IPagerCache` implementation: dictionary by page number, LRU of clean unpinned pages, dirty list, write-snapshot pool (max 32) |
| `IPagerCache` | `IPagerCache.cs` | Cache contract |
| `PagerCrashInjection` | `PagerCrashInjection.cs` | Test hook that throws at named `PagerCrashPoint`s |

## Flow

**Read path.** `Pager.SharedLock` (from `Open` state): obtain SHARED; bump
`_fileReadEpoch`; read header state if no WAL is open
(`ReadDatabaseHeaderState`: version, schema-format and page-size checks; with a
WAL the published snapshot is authoritative for page 1 too, and the main-file
header could only show an older checkpointed image); open
`<db>-wal` if it exists (switches journal mode to WAL); register a WAL reader
slot; in rollback modes run `RecoverFromJournalIfNeeded` and re-read the
header; without a WAL, compare header bytes 24-43 with the last seen copy
(`DetectExternalDatabaseChange`, see
[concurrency-and-locking.md](concurrency-and-locking.md)). `Pager.Get(pgno)`:
- WAL open: fetch or create the cache entry; if not dirty and not loaded, read
  from the WAL snapshot (`Wal.Read`) or else the file. Loaded pages are kept
  until the BTree clears the cache on snapshot change.
- No WAL: clean pages whose `FileReadEpoch` differs from the current epoch are
  re-read from the file, so each new shared lock re-validates every page it
  touches and another connection's commit is visible even if it did not bump
  the change counter.

**Write path.** `Pager.Write(pg)` -> `Begin` if needed (rollback: RESERVED
lock; WAL: no file lock), snapshot capture for memory DB/savepoints, journal
the before-image, mark writable and dirty.

**Commit.** `CommitPhaseOne(noSync)` -> WAL path (see [wal.md](wal.md)) or
rollback path (see [rollback-journal.md](rollback-journal.md)); state becomes
`Writer_Finished`. `CommitPhaseTwo` cleans the cache, finalises the journal
(delete/truncate/zero header), releases all locks (and the WAL reader slot),
and returns to `Open` (`Reader` for memory DBs).

**Rollback.** After a phase one that named a super-journal which no longer exists, the transaction
is committed: the pager keeps its pages and only deletes the journal (`IsCommittedBySuperJournal`,
[rollback-journal.md](rollback-journal.md#multi-file-commits-super-journal)). Otherwise file DBs replay the journal (`PlaybackJournal`) — which also
restores cached pages — sync the database when the commit had already written
it, then delete the journal (kept as a hot journal if replay or sync fails;
see [rollback-journal.md](rollback-journal.md)); memory DBs restore the
transaction write snapshot. `_dbSize` reverts to `_dbOrigSize`.

**Savepoints.** `SavepointNames` lists the open named savepoints; an attached database that joins a
write transaction opens the same names (see [../api/attached-databases.md](../api/attached-databases.md)).
`OpenSavepoint`/`BeginNamedSavepoint` take a `PCache` write
snapshot; pages are copied into every open snapshot the first time they are
written after it (`CaptureWriteSnapshots`, also from `TruncateImage` and
`MovePage`). Rolling back restores from the snapshot, so journal playback is
only a fallback when no snapshot exists.

**Locks.** `ObtainLock` retries `IVirtualFile.Lock` on `Busy` with the busy
handler or a sleep loop (1-5 ms steps up to `_busyTimeoutMs`), counting
contention. `UnlockDb(None)` also disposes the WAL reader registration.

**Connection probe.** `SatsaviConnection.Open` installs one
`StorageConnectionProbe` per file connection (`BTree.ConfigureConnectionProbe`;
`Storage/Core/StorageConnectionProbe.cs`): whether other connections of this
process share the database, whether this connection holds the writer role, and
whether a connection of this process is inside group commit. It is a single
object rather than delegates, so it adds no field to `:memory:` pagers and no
allocation to their open (`ApiAllocationBaselineTests`, `connection_open_close`).
`OpenWal` passes it to `Wal.Open` ([wal.md](wal.md), recovery and open); a
failed `Wal.Open` closes the WAL handle.

**Leaving WAL.** `LeaveWal` releases an idle read snapshot, takes SHARED ->
RESERVED -> EXCLUSIVE, checks the connection probe
(`SharedWithLocalConnections`) and foreign processes, checkpoints (TRUNCATE), deletes `-wal`, and unlocks.

**Checkpoint and backup.** `Pager.Checkpoint` takes RESERVED, refreshes the
WAL snapshot, runs `Wal.Checkpoint`, then drops back to SHARED. `BackupTo`
takes EXCLUSIVE, checkpoints the WAL (mode 0), fsyncs, copies the file in
128 KiB chunks to the destination and fsyncs it.

## Page cache details

| Property | Value / behaviour |
|----------|-------------------|
| Key | `uint` page number (per pager instance) |
| Capacity | `_nMax` default 2,000; `SatsaviConnection` sets `_pageCacheSizePages` (default 2,000) via `BTree.SetCacheSize`; `SetCacheSize` evicts down to the new limit when purgeable |
| Eviction | LRU of clean, unpinned pages; recycled `PgHdr` reused via `PrepareForReuse` |
| Invalidation | `Pager.ClearCache` (snapshot change, checkpoint), `InvalidateCachedPage`, `TryInvalidateIncrementalWalPages`, `Truncate` |
| Buffers | Page data rented from `ArrayPool<byte>.Shared` and returned on drop/clear (`PgHdr.Return`, no clearing). `PCache.Fetch` zeroes `Data` of every new or recycled header before handing it out, because `ArrayPool<byte>.Shared` is process-wide and an in-memory pager never reads a page it has not written |
| Thread-safety | None. Every member is unsynchronized; one connection (one pager) must be used by one thread at a time. Only the metric counters on `Pager` use `Interlocked` |
| Stats | `NHit`, `NMiss`, `NWrite`, evictions, dirty count (`GetOperationalMetrics`) |
| Content version | `Pager.ContentVersion` increments on `Write`, `Rollback`, savepoint rollback, `TruncateImage`, `MovePage`, `ClearCache`, WAL page invalidation and each rollback-journal `SharedLock`. Equal values mean the pager returns the same bytes for every page. The executor uses it to keep cursor row caches across executions (`docs/modules/execution/cursors.md`) |

## Process-wide state

| Field | Holds | Cleared by | Notes |
|-------|-------|-----------|-------|
| `PagerCrashInjection.s_shouldCrash` | Test predicate | `PagerCrashInjection.Clear` | Global to the process: when set, every pager in the process can throw, and `Wal.Write`/`WriteBatch` switch to split header/data writes |

Everything else in the pager is per instance. Page buffers come from the
process-wide `ArrayPool<byte>.Shared` and are returned with their contents
intact; the zeroing in `PCache.Fetch` is what keeps one database's page bytes
from appearing in another. Before it existed, a new `:memory:` database could
read page 1 of a recently closed file database as its own `satsavi_master`
(PLAN W1.1; `CrossDatabaseStateIsolationTests`).

## Tests

`tests/SatsaviDB.Tests/Storage/PageCacheLifecycleTests.cs`,
`tests/SatsaviDB.Tests/Concurrency/CrossDatabaseStateIsolationTests.cs`,
`PageCacheTinyCacheDatabaseTests.cs`, `MemoryDatabaseStorageTests.cs`;
`tests/SatsaviDB.Tests/Durability/PagerCrashInjectionTests.cs`,
`PagerCrashRecoveryTests.cs`, `StorageRecoveryTests.cs`,
`TransactionErrorHandlingTests.cs`.

## How to change it

- Keep main-file writes inside the listed functions; any new path that writes
  the main file before commit breaks rollback-journal recovery.
- Adding a crash boundary: add a `PagerCrashPoint` value and a
  `PagerCrashInjection.MaybeCrash` call, then cover it in
  `PagerCrashInjectionTests`/`PagerCrashRecoveryTests`.
- Gate: `tools/durability-gate.ps1`, then `tools/storage-soak.ps1`.

## Known issues and risks

- **Large transactions are fully memory resident.** With no spill, every dirty
  page stays in `PCache` until commit regardless of `cache_size`
  (`PCache.Fetch` allocates a new `PgHdr` when `Evict` returns null).
- `PagerFlags.CacheSpill`, `SetSpillSize`, `SetMmapLimit`, `MaxPageCount`,
  `Sync(superJournal)` arguments and `PagerState.Writer_CacheClean` /
  `Writer_Dbmod` have no behaviour.
- `Pager.DataVersion` returns the page count, so it does not change when a
  commit modifies pages without growing the file.
- `Pager.Checkpoint` ends with `UnlockDb(LockType.Shared)` even when the pager
  was in `Open` state, leaving a SHARED file lock held until the next
  transaction end.
