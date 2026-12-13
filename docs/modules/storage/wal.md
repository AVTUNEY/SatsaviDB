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
  slot is mid-registration (checksum mismatch counts as frame 0). It checks
  again right before the reset, after setting the reset owner in `-shm`
  (`WalIndexFile.BeginReset`); a reader registers, then checks that owner and
  the published state (`Pager`), and retries when a live reset is running.
  One of the two always sees the other, whatever the timing (ADR-0031).
- **W6. Recovery accepts only whole, checksummed commits.**
  `Wal.RecoverFromExistingWal` scans frames until a zero page number, short
  read or checksum mismatch, and keeps only frames up to the last frame with a
  non-zero commit size.
- **W7. `-shm` is a cache, not a source of truth.** It is never fsynced
  (`WalIndexFile.PublishLocked`): FULL commits sync the WAL before publication
  and a missing or torn index is rebuilt from the WAL, while an fsync there
  serialised every commit (NORMAL/OFF included) and doubled the durability
  barrier. `Wal.Open` reconciles it against the scanned WAL (below).
- **W11. Opening a connection never moves the published head backwards and
  never publishes a live staged batch.** `Wal.Open` reads the published state
  before scanning, so the scan covers it, and changes the published state only
  while holding the writer lock (below). Before this, a connection that scanned
  the WAL just before another connection's commit was published republished
  its shorter scan with a new generation: the commit disappeared, even for its
  own writer, and the next writer overwrote its frames
  ([ADR-0026](../../adr/0026-wal-open-reconciliation-under-writer-lock.md),
  `WalOpenReconciliationRaceTests`).
- **W12. A failed commit forgets its unpublished frames.** When the group-commit
  or direct-commit hook fails, `Wal.ForgetUnpublishedCommit` clears this commit's
  staged header if it is still the newest and trims the connection's local frame
  index to the published head (or forces a rescan). Without it, a group
  follower whose batch fsync failed kept an index pointing at truncated frames
  and could not read its own table (`GroupCommitFailureTests`).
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
- `Wal.Checkpoint` refreshes its snapshot after it holds the writer lock, never before, and does not reset the WAL
  while a reader is registered or a staged commit is live (ADR-0031). Refreshing first lost commits.

## Commit flow (FULL, single process)

1. Writer holds the writer gate (see [concurrency-and-locking.md](concurrency-and-locking.md)).
2. `Wal.SavePoint` refreshes the snapshot and records `_nFrames`.
3. `Wal.WriteBatch` builds every frame for the sorted dirty list into one
   buffer and issues one `Write` at `FrameOffset(first)`. When
   `PagerCrashInjection` is configured, `Wal.Write` splits each frame into a
   header write and a data write so fault campaigns get deterministic
   header/data crash boundaries.
4. `Wal.StageCommit` writes staged frame-map entries and the staged header
   under the coordination lock (fails `Busy` if the published sequence moved
   or another live process owns the staged slot). A new batch writes only the
   frames after its published base (`WriteStagedFrameMap`); published entries
   are already in the ring.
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

Frames past the committed size are skipped. When a checkpoint resets the WAL and
the file is longer than the committed size (after `VACUUM`), `TruncateDatabase`
cuts and syncs the file before the new WAL header is written. No reader is
registered at that point, and a crash in between finds the whole commit in the WAL.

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

`Wal.Open` opens `<db>-wal` via the VFS and loops (at most 1,000 rounds, 1 ms
apart, then `Busy`):
1. Read the published state, then scan the WAL (`ScanWal`: committed prefix,
   W6). The order matters: frames are written before they are published, so a
   scan taken after the read covers every published frame of that generation.
2. If the index describes the scan (sequence non-zero, same salts, published
   frame <= scanned frame), adopt it (`TryAdoptPublishedState`). Frames past
   the published head are published only under the writer lock, after
   re-reading the published state, finding no live staged batch and scanning
   again (`TryPublishUnpublishedTail`); that recovers a tail left by a process
   that crashed after its WAL sync. Without the lock, or with a live staged
   batch, the local view is trimmed to the published frame. A changed
   published sequence restarts the loop.
3. Otherwise (no valid header, empty or foreign `-shm`), take the writer lock
   with zero timeout (`TryInitializeIndex`), re-read and re-scan; write a fresh
   header if there is none and publish the scan with generation + 1. If the
   lock is held, sleep and retry: the holder is a live writer that keeps the
   index consistent, so the next round sees a scan the index describes.

A staged batch is live when its owner is another live process, or this process
with a connection inside group commit (`WalIndexFile.HasLiveStagedCommit`,
`DatabaseEnvironment.HasGroupCommitInFlight`, counted from before the committer
releases the writer role until its result is handled). "Holding the writer
lock" includes a connection that already holds the writer role
(`SatsaviConnection.OwnsWriterRole`), for example one switching to WAL inside
`BEGIN IMMEDIATE`. Both come from the `StorageConnectionProbe` that
`SatsaviConnection.Open` installs ([pager-and-cache.md](pager-and-cache.md)). A failed
open closes the WAL handle (`Pager.OpenWal`). Finally the local frame map
represents exactly the adopted published state and `RefreshSnapshot` catches up
from that baseline.

## Leaving WAL mode

`PRAGMA journal_mode=<rollback mode>` on a WAL database runs `Pager.LeaveWal`
([ADR-0003](../../adr/0003-leaving-wal-mode.md)): outside any transaction,
under a database EXCLUSIVE lock, and only when no other connection in this
process (`DatabaseEnvironment.HasOtherConnections`) and no live foreign process
(`Wal.HasLiveForeignProcess`) uses the database; otherwise `Busy` ("database
is locked"). It runs a TRUNCATE checkpoint, closes the WAL and deletes
`<db>-wal` with `syncDir: true`. Without `-wal` the next open stays in the
rollback mode. `-shm` is kept.

## Checkpoint internals

`Wal.Checkpoint` keeps its scratch collections (`_checkpointPageFrames`,
`_checkpointPages`) between runs, protected by `_indexLock`, so automatic
checkpoints do not rebuild them. With readers present it copies only frames
they cannot need and returns before resetting: readers keep resolving their
snapshot through the current generation (W5). FULL leaves the generation in
place after copying everything; RESTART and TRUNCATE recycle it.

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
`GroupCommitDurabilityBarrierTests.cs`, `GroupCommitFailureTests.cs`,
`WalOpenReconciliationRaceTests.cs`, `ConcurrentOpenTests.cs`,
`MultiProcessSafetyTests.cs`. `Concurrency/WalHookVfs.cs` is a test VFS that runs
an action at the end of an opener's WAL scan or before the first frame write,
counts WAL syncs and can fail the next WAL syncs.

## How to change it

- Never publish (`TryPublish`, `TryPromote*`) before the WAL fsync in FULL.
- Any change to frame or `-shm` layout is a format change (bump
  `WalIndexFile.Version`/`StagedVersion` for `-shm`).
- Gate: `tools/durability-gate.ps1` (WAL crash and I/O fault suites, hard-kill
  ledger test) and `tools/storage-soak.ps1` (multi-process WAL stress,
  checkpoint modes, backpressure).

## Known issues and risks

  A read of the two copies is accepted only when the first copy is unchanged afterwards (`WalIndexFile.IsCurrent`);
  otherwise a thread paused between the copies could return an older or empty state after other commits, and a
  commit already on disk was reported as `Busy` (`WalIndexStateReadTests`).
- **`-shm` bypasses the VFS.** `WalIndexFile` always creates real files next to
  `Path.GetFullPath(dbPath)`, so a custom or in-memory VFS still gets on-disk
  `-shm` and lock files, and `FaultInjectingVfs`'s `FaultFileRole.WalIndex` can
  never match. A staged design is in
  [ADR-0004](../../adr/0004-storage-ordering-fixes.md) (W1c.6).
- Frame checksums are not chained, and the WAL header checksum is not verified
  on recovery (`RecoverFromExistingWal` checks magic and page size only).
- Passive mode resets and truncates the WAL when no reader is registered,
  unlike SQLite's Passive.
