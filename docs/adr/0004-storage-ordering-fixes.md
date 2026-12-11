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

## Consequences
- One extra WAL fsync per non-empty checkpoint. Under FULL/EXTRA the WAL is already synced at commit, so
  the fsync finds no dirty data. Checkpoints are off the commit path except for inline autocheckpoints
  and backpressure.
- Acknowledged NORMAL-mode commits can still be lost on power loss (by design, W2 in
  `docs/modules/storage/wal.md`), but a checkpoint can no longer turn that loss into a torn database.
