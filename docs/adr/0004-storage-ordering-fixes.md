# ADR-0004. Storage sync and lock ordering fixes from the W1c review

Status: accepted
Date: 2026-12-12

## Context
The storage review (PLAN W1c) listed inferred ordering risks in the WAL checkpoint, reader registration,
group commit and file locking. Each item was first reproduced with a deterministic test; this ADR records
the ordering changes that followed. Items that could not be reproduced are not changed.

## Decision

### W1c.1 Sync the WAL before a checkpoint copies frames
`Wal.Checkpoint` copied frames into the database file without syncing the WAL. Under
`synchronous=NORMAL` (and OFF) commits publish without a WAL fsync, so the frames being copied could
still be volatile. Reproduced with a power-loss model VFS
(`WalCrashRecoveryTests.PowerLoss_DuringNormalSyncCheckpointCopy_KeepsDatabaseConsistent`: unsynced WAL
writes are discarded, database writes are kept, crash after the first copied page): the reopened
database failed `integrity_check` ("Index ... entry count mismatch") because the database held part of a
transaction whose WAL frames were gone.

Now `Wal.Checkpoint` calls `Sync(SyncFlags.Full)` on the WAL before the first database write whenever
there is at least one frame to copy. This is SQLite's order (`walCheckpoint`: sync WAL, copy, sync
database, then reset). A failed WAL sync returns before the database is touched.

### W1c.2 Re-validate the WAL snapshot after registering the reader slot
`BTree.BeginTrans` (and `AcquireStatementSnapshot`) read the published WAL state before
`Pager.SharedLock` registered the reader slot. A checkpoint in between saw no reader, copied every frame,
and (TRUNCATE/RESTART/PASSIVE) reset the WAL; the reader then registered the old generation and read
frame offsets that no longer held its pages. Reproduced deterministically by driving the two steps
separately (`WalReaderCheckpointRaceTests`): the reader counted 31 of 200 rows.

Now `Pager.RegisterCurrentWalReader` re-reads the published state after registering. If the generation or
salts differ, or the committed frame is past the snapshot (a checkpoint may already have copied those
frames into the database), it disposes the slot, refreshes the snapshot and registers again; after 100
attempts it returns `Busy`. When the snapshot changed, `BTree.BeginTrans` trips cursors and clears the page
cache. A registered slot blocks resets and limits copies to its frame, so a snapshot that is unchanged
after registration stays valid. This is SQLite's `walTryBeginRead` pattern (lock, then re-check the header).

### W1c.3 A commit does not wait for the next writer's explicit transaction
With FULL sync and group commit, a committing connection stages its frames, releases the writer role and,
as batch leader, called `FreezeWriters(Timeout.Infinite)` to get the role back for the fsync and promotion.
If the next queued writer was starting an explicit transaction, the commit returned only after that whole
transaction ended; an application that made the second transaction wait for the first commit deadlocked.
Reproduced by `GroupCommitStallTests` (the first COMMIT was still blocked after 3 s). SQLite never makes a
commit wait for a later writer.

Now a writer that takes the role for a retained lease (explicit transaction) first fsyncs the WAL and
promotes any pending staged batch of this process (`Wal.PromotePendingStagedBatch`, called from
`DatabaseEnvironment.Attach`), exactly what the leader would do under the role. The leader queues with
`FreezeWritersUnlessPromoted` and stops waiting once the published head covers its frame; if, after the
batch closes, an own-process staged state is still pending it queues again for that frame. Promotion still
happens only while holding the writer role and only after a WAL fsync, so visibility and durability rules
are unchanged. Autocommit writers keep the batching behaviour.

### W1c.4 Path keys follow the file system's case sensitivity
`DatabaseEnvironment.Environments`, `WalIndexFile.ProcessLocks` and `PersistentByteLock.Handles` compared
paths with `OrdinalIgnoreCase`. On a case-sensitive file system `a.db` and `A.db` shared one environment:
one writer queue and the writer lock file of whichever path registered first, so a process writing `A.db`
locked `a.db-shm.writer-lock` and another process could write `A.db` at the same time. Reproduced on a
case-sensitive APFS image (`DatabasePathCaseTests` with `TMPDIR` on that volume: `BEGIN IMMEDIATE` on the
second file failed "another connection owns this database's writer role").

Keys now come from `DatabasePathKey.For`: the full path, upper-cased only on Windows and on macOS volumes
that report themselves case-insensitive (`pathconf _PC_CASE_SENSITIVE`). Dictionaries compare `Ordinal`.

### W1c.5 Rollback-mode writers hold PENDING while waiting for EXCLUSIVE
`DefaultFile.Lock` went from RESERVED straight to EXCLUSIVE, and a failed attempt released everything above
RESERVED, so new readers kept acquiring SHARED between the writer's retries. With overlapping readers the
writer never saw zero readers and its commit failed with `Busy` ("commit failed: Busy",
`RollbackWriterStarvationTests`). SQLite takes PENDING first and keeps it while existing readers drain.

Now a RESERVED holder asking for EXCLUSIVE first takes PENDING in both `FileLockTable` and
`CrossProcessFileLock` and keeps it when EXCLUSIVE is refused; new SHARED requests fail with `Busy` until the
writer finishes. `Pager.Begin` drops back to RESERVED when `BEGIN EXCLUSIVE` gives up, so a failed begin does
not keep blocking readers.

### W1c.6 `-shm` and its lock files outside the VFS (design only, not implemented)
`WalIndexFile` opens `<db>-shm`, `.coord-lock` and `.writer-lock` with `FileStream`, `MemoryMappedFile`
and libc `flock`, so `FaultInjectingVfs` (`FaultFileRole.WalIndex`) never sees them and a custom VFS still
gets real files. Moving them behind the VFS changes how every process coordinates, so it is not done here.
Proposed steps, each with its own review:
1. Introduce an internal `IWalIndexStorage` (map region, barrier, byte lock acquire/release, process
   liveness) implemented first by the current code unchanged (`FileWalIndexStorage`), and make
   `WalIndexFile` and `DatabaseEnvironment` use only that seam. No behaviour change; fault tests can wrap it.
2. Let `IVirtualFileSystem` opt in (for example an internal `IWalIndexProvider` checked with `is`) so
   `MemoryVfs` provides an in-memory index and `FaultInjectingVfs` wraps the default one with
   `FaultFileRole.WalIndex` rules. Public `IVirtualFile.Shm*` members stay unused until a public design
   is approved.
3. Add fault tests for map failure, lock failure and torn header writes; then decide whether DELETE mode
   should stop creating `-shm` files at all.

## Consequences
- One extra WAL fsync per non-empty checkpoint. Under FULL/EXTRA the WAL is already synced at commit, so
  the fsync finds no dirty data. Checkpoints are off the commit path except for inline autocheckpoints
  and backpressure.
- Every WAL read transaction reads the published `-shm` header once more after registering (memory
  mapped, no syscall). A reader that races a commit or checkpoint starts on the newer snapshot.
- Acknowledged NORMAL-mode commits can still be lost on power loss (by design, W2 in
  `docs/modules/storage/wal.md`), but a checkpoint can no longer turn that loss into a torn database.
- Linux case-folding directories are treated as case-sensitive, so one file opened under two spellings
  there gets two environments; the OS file locks still keep its writers exclusive.
