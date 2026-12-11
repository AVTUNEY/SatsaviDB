# ADR-0003. Leaving WAL mode checkpoints, deletes the WAL and requires sole access

Status: accepted
Date: 2026-12-12

## Context
WAL mode is not recorded in the database header; it is detected by the existence of `<db>-wal`
(`Pager.OpenExistingWalIfPresent`). `PRAGMA journal_mode=delete` (or any rollback mode) on a WAL
database called `Pager.CloseWal`, which closed the handle without a checkpoint and left the file. The
pragma returned `delete`, the next transaction reopened the WAL and the mode silently became `wal`
again, also after reopen (PLAN W0.6). Committed frames stayed only in the WAL.

SQLite (verified with `sqlite3` 3.54 through Python) leaves WAL only when no other connection has the
database open (`database is locked` otherwise), refuses inside a transaction (`cannot change out of wal
mode from within a transaction`), checkpoints every frame, deletes `-wal`, and stays in the new mode
across reopen.

In SatsaviDB an idle connection in WAL mode holds no database file lock, so a file lock alone cannot tell
whether another connection still has the WAL open. Deleting the file under such a connection would let it
append frames to an unlinked file and lose them.

## Decision
`BTree.SetJournalMode` leaving WAL calls `Pager.LeaveWal`, which:
1. fails with `Error` when the connection is in an explicit or write transaction (a statement read
   snapshot is ended first, as `BTree.Checkpoint` does);
2. takes SHARED, RESERVED, then EXCLUSIVE on the database file and holds it to the end, so no new
   connection can open the WAL while it is being removed;
3. fails with `Busy` if any other connection in this process uses the same `DatabaseEnvironment`
   (`DatabaseEnvironment.HasOtherConnections`, through the probe installed by
   `SatsaviConnection.Open`) or any live foreign process is registered in `-shm`
   (`Wal.HasLiveForeignProcess`);
4. runs a TRUNCATE checkpoint (database fsync before the WAL reset, unchanged), closes the WAL and
   deletes `<db>-wal` through the VFS with `syncDir: true`;
5. sets the journal mode and releases the lock. The B-tree drops page 1 and clears its cache.

`-shm` and its lock files stay; they coordinate writers in every journal mode. The VDBE reports `Busy`
as `database is locked` and the transaction case with SQLite's message.

## Consequences
- The mode switch is durable: every committed frame is in the fsynced database file before `-wal` is
  removed. A crash before the delete leaves an empty or partially checkpointed WAL that recovery replays;
  the database reopens in WAL mode with all committed rows
  (`WalCrashRecoveryTests.Reopen_AfterCrashWhileLeavingWal_KeepsCommittedContent`).
- A process that keeps a second connection or a background checkpoint connection open cannot leave WAL
  until it closes them, as in SQLite.
- Tests: `tests/SatsaviDB.Tests/Storage/WalJournalModeSwitchTests.cs`,
  `MultiProcessSafetyTests.LeavingWal_WhileSecondProcessHasConnection_FailsBusyAndKeepsWal`.
