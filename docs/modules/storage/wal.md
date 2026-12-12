# Write-ahead log

**Purpose.** In WAL mode, commits append page frames to `<db>-wal` instead of
modifying the database file. A memory-mapped `<db>-shm` (`WalIndexFile`)
publishes which prefix of the WAL is committed so other connections and
processes can read consistent snapshots. Checkpoints copy committed frames back
into the database and recycle the WAL.

**Folder / namespace.** `src/SatsaviDB/Storage/Wal/` (`Wal.cs`,
`WalIndexFile.cs`, `WalIndexState.cs`), namespace `SatsaviDB.Storage`.
Commit wiring: `Pager.CommitPhaseOne`; group commit and backpressure:
`Api/Connection/SatsaviConnection.WriterCoordination.cs`.

**Depends on / used by.** `Wal` uses the VFS for `<db>-wal`; `WalIndexFile`
uses `FileStream`, `MemoryMappedFile` and libc `flock` directly. Used by
`Pager` and `DatabaseEnvironment`.

Byte layouts of the WAL header, frames and `-shm` are in
[file-format.md](file-format.md).

## Concepts

| Term | Meaning | Where |
|------|---------|-------|
| Frame | 24-byte header + one page image; the last frame of a commit carries the database size | `Wal.Write`, `Wal.WriteBatch` |
| Generation | Counter bumped each time the WAL is reset; frames are only meaningful within one generation and salt pair | `Wal._generation`, `WalIndexState.Generation` |
| Published state | Committed frame count, page count, salts, generation, sequence; what readers use | `WalIndexFile.ReadState`, `TryPublish`, `TryPromoteStaged` |
| Staged state | A written-but-not-yet-synced commit (or batch of commits) that later writers may build on | `WalIndexFile.TryStage`, `ReadStagedState` |
| Sequence | Monotonic publication counter; changes mean "refresh your snapshot" | `WalIndexState.Sequence` |
| Frame-map ring | 8,192 `[frame, page]` entries in `-shm` so readers can catch up incrementally without rescanning the WAL | `WalIndexFile.TryReadFrameMap` |
| Reader slot | `(pid, generation, maxFrame)` for each open read snapshot; limits checkpoints | `WalIndexFile.RegisterReader`, `TryGetOldestReaderFrame` |

## Invariants

- A WAL-mode rollback discards the connection's page cache and page 1 (`BTree.Rollback` → `DiscardRolledBackWalPages`). WAL frames are written only at commit, so the cache is the only place rolled-back page images live; `Pager.Rollback` alone only marks them clean. Pinned by `RollbackVisibilityTests`.
- A connection whose pager is still in rollback mode joins an existing `-wal` file when it refreshes its statement snapshot, not only when it takes a shared lock (`Pager.RefreshWalSnapshot` → `OpenExistingWalIfPresent`, outside write transactions). Joining moves the WAL snapshot version, which clears the page cache and reloads a changed schema before the statement compiles. Pinned by `WalSwitchSchemaVisibilityTests`.
- **W1. Frames are durable before they are visible (FULL/EXTRA).**
  `Pager.CommitPhaseOne` with synchronous >= FULL: `WritePagesThroughWal` ->
  `Wal.StageCommit` -> fsync -> promote. The fsync is `Wal.Sync` (no group
  commit), `Wal.SynchronizeAndPromoteOwn` (another live process shares the
  `-shm`), or the group leader's `Wal.SynchronizeAndPromoteLatest`. Promotion
  (`TryPromoteStaged`/`TryPromoteLatestStaged`) is what readers observe.
- **W2. NORMAL and OFF publish without syncing.** `CommitPhaseOne` calls
  `Wal.PublishCommit` directly; acknowledged commits can be lost on power loss
  (matches `docs/production-hardening.md`).
- **W3. A failed commit removes its frames.** On any error after the WAL
  savepoint, `Wal.AbandonStagedCommit` + `Wal.SavePointUndo` truncate the file
  back to the pre-commit frame and rebuild the index; a failed group fsync runs
  `DiscardStagedBatch` (truncate to the published frame).
- **W4. WAL synced before copy, data synced before the WAL is recycled.**
  `Wal.Checkpoint` fsyncs the WAL before writing the first page into the
  database (so a power cut mid-copy can always be repaired by replaying the
  WAL, also under NORMAL/OFF where commits did not sync it), writes pages,
  patches header bytes 28-31, then `dbFile.Sync(SyncFlags.Full)` before
  `WriteWalHeader` (new salts) and publishing generation+1. Same order as
  SQLite's `walCheckpoint` ([ADR-0004](../../adr/0004-storage-ordering-fixes.md)).
- **W5. No reset while a reader might use the generation.** `Wal.Checkpoint`
  copies only frames `<= min(oldest reader frame, nFrames)` and returns before
  resetting if any reader slot of the current generation exists, or if any
  slot is mid-registration (checksum mismatch counts as frame 0).
- **W6. Recovery accepts only whole, checksummed commits.**
  `Wal.RecoverFromExistingWal` scans frames until a zero page number, short
  read or checksum mismatch, and keeps only frames up to the last frame with a
  non-zero commit size.
- **W7. `-shm` is a cache, not a source of truth.** It is never fsynced
  (comment in `WalIndexFile.PublishLocked`); `Wal.Open` reconciles it against
  the scanned WAL (below).
- **W9. A reader slot is registered before its snapshot is trusted.** The
  snapshot is read (`Wal.RefreshSnapshot`) before `Pager.SharedLock` registers
  the slot, so `Pager.RegisterCurrentWalReader` re-reads the published state
  after registering; if the generation or salts changed or the committed frame
  moved past the snapshot (`Wal.PublishedStateMovedPastSnapshot`), it drops the
  slot, refreshes, and registers again (at most 100 retries, then `Busy`).
  The B-tree then discards the page cache (`ConsumeSnapshotMovedDuringLock`).
  Same idea as SQLite's `walTryBeginRead` header re-check
  ([ADR-0004](../../adr/0004-storage-ordering-fixes.md)).
- **W10. A statement compiles against the snapshot it executes on.**
  `BTree.AcquireStatementSnapshot` registers the reader slot (W9 re-take
  included) before `SatsaviConnection.SynchronizeWithWalSnapshot` compares
  the snapshot and reloads a changed schema, and the slot is kept until the
  statement's read transaction ends, so the `Transaction` opcode finds the
  pager already in the reader state and cannot move the snapshot. A schema
  reload ends its own read transactions, so the connection re-acquires and
  re-checks until the snapshot is unchanged (at most 100 rounds, then
  `Busy`). An idle registered slot left by a statement that never began a
  transaction is released before the next acquisition
  (`BTree.ReleaseIdleWalReader`). Tests: `WalSnapshotRetakeSchemaTests`.
- **W8. Torn `-shm` headers are detected.** Two header copies, written with a
  zeroed-checksum-first protocol (`PublishChecksummedBlock`) and read only if
  the checksum is stable and valid (`CopyStableChecksummedBlock`).

## Commit flow (FULL, single process)

1. Writer holds the writer gate (see [concurrency-and-locking.md](concurrency-and-locking.md)).
2. `Wal.SavePoint` refreshes the snapshot and records `_nFrames`.
3. `Wal.WriteBatch` builds every frame for the sorted dirty list into one
   buffer and issues one `Write` at `FrameOffset(first)` (split writes only
   when `PagerCrashInjection` is configured).
4. `Wal.StageCommit` writes staged frame-map entries and the staged header
   under the coordination lock (fails `Busy` if the published sequence moved
   or another live process owns the staged slot).
5. `Pager._walGroupCommit` = `SatsaviConnection.CommitWalGroup`: when no other
   live process is attached, releases the writer role and joins
   `GroupCommitCoordinator`; the leader re-acquires the
   writer role (`FreezeWriters`), fsyncs the WAL once and promotes the latest
   staged state for the whole batch.
6. `Wal.ObservePromotedBatch` checks the published head covers this commit and
   refreshes the local snapshot.

## Sync points

| Event | Sync | Code |
|-------|------|------|
| Commit, FULL/EXTRA (or `FullFsync`) | WAL `Sync(Full)` before promotion | `Pager.CommitPhaseOne`, `Wal.Synchronize*` |
| Commit, NORMAL/OFF | none | `Wal.PublishCommit` |
| Checkpoint start | WAL `Sync(Full)` before the first page is copied (only when there are frames to copy) | `Wal.Checkpoint` |
| Checkpoint copy | database `Sync(Full)` after copy, before reset | `Wal.Checkpoint` |
| Checkpoint reset | WAL `Sync(Full)` after header rewrite/truncate | `Wal.Checkpoint` |
| New WAL header on open | none | `Wal.WriteWalHeader` from `Wal.Open` |
| `-shm` updates | never | `WalIndexFile` |

`DefaultFile.Sync(Full)` calls `fsync` (Unix) or `FlushFileBuffers` (Windows)
via `NativeFileSync.Flush`; it does not use macOS `F_FULLFSYNC`.

## Checkpoint modes

`SatsaviCheckpointMode`: Passive 0, Full 1, Restart 2, Truncate 3. All modes
first try the WAL writer lock with zero timeout (unless the caller already owns
it) and return `Busy` if it is held, then copy safe frames and fsync the DB.

| Mode | Readers present | No readers |
|------|-----------------|------------|
| Passive | copy safe prefix, `OK` | copy all, reset WAL, truncate to 32 bytes |
| Full | copy safe prefix, `Busy` | copy all, keep WAL generation, `OK` |
| Restart | copy safe prefix, `Busy` | copy all, reset WAL, keep file length |
| Truncate | copy safe prefix, `Busy` | copy all, reset WAL, truncate to 32 bytes |

Triggers: `PRAGMA wal_checkpoint` / `SatsaviConnection.Checkpoint`;
`SatsaviConnection.AutoCheckpointWalIfNeeded` when frames >=
`WalAutoCheckpoint` (default 1000) runs Passive inline, or schedules
`DatabaseEnvironment.ScheduleBackgroundCheckpoint` (Truncate on a private
connection) when `BackgroundWalCheckpoint` is set; writer backpressure
(`ApplyWalBackpressure`) runs Truncate with the owned writer lock when frames
>= `WalMaxFrames` (default 8,192) and fails `Busy` after the busy timeout.

## Snapshot refresh

`Wal.RefreshSnapshot` reads the published state; if the sequence is unchanged
nothing happens. If the generation and salts match and the frame map covers
the gap, the new frames are appended to the local index (incremental);
otherwise the WAL file is rescanned. `BTree.RefreshReadSnapshot` then clears
the whole page cache when the version or sequence changed. Writers use
`Wal.RefreshStagedWriterSnapshot`, which also adopts staged frames so the next
writer can append behind an unsynced batch; `BTree.RefreshWriterSnapshot`
invalidates only the changed pages when none is pinned.

## Recovery and open

`Wal.Open`: open `<db>-wal` via the VFS; if the header is valid, recover the
committed prefix (W6), else write a fresh header. Then reconcile with
`-shm`: if the salts match and published <= recovered, publish the recovered
tail under the writer lock (on `Busy`, trim the local view to the published
frame); otherwise bump the generation and publish the scanned state. Finally
refresh from the published baseline.

## Leaving WAL mode

`PRAGMA journal_mode=<rollback mode>` on a WAL database runs `Pager.LeaveWal`
([ADR-0003](../../adr/0003-leaving-wal-mode.md)): outside any transaction,
under a database EXCLUSIVE lock, and only when no other connection in this
process (`DatabaseEnvironment.HasOtherConnections`) and no live foreign process
(`Wal.HasLiveForeignProcess`) uses the database; otherwise `Busy` ("database
is locked"). It runs a TRUNCATE checkpoint, closes the WAL and deletes
`<db>-wal` with `syncDir: true`. Without `-wal` the next open stays in the
rollback mode. `-shm` is kept.

## Process-wide state

| Field | Key | Holds | Cleared |
|-------|-----|-------|---------|
| `WalIndexFile.ProcessLocks` | `DatabasePathKey.For(lock-file path)`, `Ordinal` | `SemaphoreSlim(1,1)` serialising threads of this process before `flock` | Never; one entry per lock file ever opened |
| `PersistentByteLock.Handles` (guarded by `HandleGate`) | `DatabasePathKey.For(lock-file path)`, `Ordinal` | Ref-counted shared descriptor | Removed when the last `PersistentByteLock` for the path is disposed |

Each `Wal` owns its own `WalIndexFile` mapping; `DatabaseEnvironment` owns one
more for writer/process coordination.

## Crash points

`PagerCrashPoint` values exercised by tests: `AfterWalHeaderWrite`,
`AfterWalFrameHeaderWrite`, `AfterWalFrameDataWrite`, `AfterWalSync`,
`AfterWalCheckpointPageWrite`, `AfterWalCheckpointDbSync`,
`AfterWalCheckpointHeaderWrite`, `AfterWalIndexStagedFrameMapWrite`,
`AfterWalIndexStagedHeaderWrite`, `AfterWalIndexPublishedFrameMapWrite`,
`AfterWalIndexPublishedHeaderWrite`, `AfterWalIndexStagedClear`.

## Tests

`tests/SatsaviDB.Tests/Storage/WalPrototypeTests.cs`, `WalIndexFileTests.cs`,
`WalFrameMapTests.cs`; `tests/SatsaviDB.Tests/Durability/WalCrashRecoveryTests.cs`,
`WalIoFaultTests.cs`; `tests/SatsaviDB.Tests/Concurrency/GroupCommitCoordinatorTests.cs`,
`MultiProcessSafetyTests.cs`.

## How to change it

- Never publish (`TryPublish`, `TryPromote*`) before the WAL fsync in FULL.
- Any change to frame or `-shm` layout is a format change (bump
  `WalIndexFile.Version`/`StagedVersion` for `-shm`).
- Gate: `tools/durability-gate.ps1` (WAL crash and I/O fault suites, hard-kill
  ledger test) and `tools/storage-soak.ps1` (multi-process WAL stress,
  checkpoint modes, backpressure).

## Known issues and risks

- **`-shm` bypasses the VFS.** `WalIndexFile` always creates real files next to
  `Path.GetFullPath(dbPath)`, so a custom or in-memory VFS still gets on-disk
  `-shm` and lock files, and `FaultInjectingVfs`'s `FaultFileRole.WalIndex` can
  never match. A staged design is in
  [ADR-0004](../../adr/0004-storage-ordering-fixes.md) (W1c.6).
- Frame checksums are not chained, and the WAL header checksum is not verified
  on recovery (`RecoverFromExistingWal` checks magic and page size only).
- Passive mode resets and truncates the WAL when no reader is registered,
  unlike SQLite's Passive.
