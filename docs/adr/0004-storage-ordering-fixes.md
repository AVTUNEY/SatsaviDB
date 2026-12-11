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

## Consequences
- One extra WAL fsync per non-empty checkpoint. Under FULL/EXTRA the WAL is already synced at commit, so
  the fsync finds no dirty data. Checkpoints are off the commit path except for inline autocheckpoints
  and backpressure.
- Every WAL read transaction reads the published `-shm` header once more after registering (memory
  mapped, no syscall). A reader that races a commit or checkpoint starts on the newer snapshot.
- Acknowledged NORMAL-mode commits can still be lost on power loss (by design, W2 in
  `docs/modules/storage/wal.md`), but a checkpoint can no longer turn that loss into a torn database.
