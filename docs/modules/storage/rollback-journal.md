# Rollback journal

**Purpose.** In DELETE, TRUNCATE and PERSIST journal modes, the pager saves the
original image of each page it is about to modify into `<db>-journal`, then
overwrites the database file in place at commit. After a crash, the journal is
replayed to restore the pre-transaction state.

**Folder / namespace.** No separate type: the code lives in
`src/SatsaviDB/Storage/Pager/Pager.cs` (`JournalPage`, `WriteJournalHeader`,
`SyncJournal`, `WriteDirtyPages`, `CommitPhaseOne`, `CommitPhaseTwo`,
`DeleteJournal`, `ZeroJournalHeader`, `RecoverFromJournalIfNeeded`,
`PlaybackJournal`, `ApplyJournalRecords`). Header constants: `JournalHeader`
in `PagerState.cs`. Byte layout: [file-format.md](file-format.md).

**Depends on / used by.** VFS (`OpenFlags.MainJournal`); file locks from
`DefaultFile`. Used whenever `Pager._wal == null` and the journal mode is not
`Off`.

## Invariants (ordering)

- Every write transaction writes a fresh journal header at offset 0 before its first record
  (`JournalPage` → `OpenJournal`, `StartJournalForTransaction` whenever `_journalOff == 0`). TRUNCATE and PERSIST
  close the journal handle at the end of each transaction and reset the offset; PERSIST truncates
  the stale tail before the header. A journal whose 28-byte header is all zero is not hot
  (`RecoverFromJournalIfNeeded`), matching SQLite. Pinned by `PersistJournalModeTests`.
- **J1. Before-image first.** `Pager.Write` calls `JournalPage` before the page
  becomes `Writeable`/dirty. The first journalled page opens the journal with
  `Create|Exclusive|MainJournal` and writes the 28-byte header with record
  count `-1`.
- **J2. Main file untouched until commit.** See
  [pager-and-cache.md](pager-and-cache.md) (no spill). Hence a crash before
  `CommitPhaseOne` leaves the database file unchanged.
- **J3. Commit ordering** in `Pager.CommitPhaseOne` (rollback branch):
  1. `ObtainLock(Exclusive)` — waits for readers to release SHARED so no reader
     can see a mix of two commits.
  1a. `IncrementChangeCounter` — if the transaction changed a page, journal page
     1 (if not yet journalled) and increment the change counter (offset 24),
     copying it to offset 92; once per transaction (`_changeCountDone`).
  2. If synchronous != OFF: `SyncJournal` writes the real record count at
     header offset 8, then `Sync`s the journal.
  3. `WriteDirtyPages` writes dirty pages in page order (stamping the page
     count into page 1).
  4. If synchronous != OFF: `Sync` the database file.
- **J4. Commit point = journal finalisation** in `Pager.CommitPhaseTwo`
  (`FinalizeJournal`): TRUNCATE truncates it to 0, PERSIST zeroes the 28-byte
  header, every other mode deletes the file (`IVirtualFileSystem.Delete(path,
  syncDir: true)`, which fsyncs the directory in `DefaultVfs`), so a disk
  journal opened before a switch to MEMORY or OFF is not left behind. An
  in-memory journal is only discarded. Locks are released afterwards.
- **J5. A journal is "hot" only if its record count is positive.**
  `RecoverFromJournalIfNeeded` deletes a journal whose count is `<= 0`
  without replay: such a journal was never synced, so (by J2/J3) the database
  was not yet modified.
- **J6. Records are verified before replay.** `ApplyJournalRecords` stops with
  `Corrupt` on a zero page number, a record past end of file, or a byte-sum
  checksum mismatch.

Sync flags: `SyncType` maps FULL/EXTRA (or `FullFsync`) to `SyncFlags.Full`
(fsync) and NORMAL to `SyncFlags.Normal`. In `DefaultFile.Sync`, `Normal` only
flushes the .NET buffer. `DefaultVfs.Open` also opens files flagged `MainDb` or
`MainJournal` with `FileOptions.WriteThrough`. Unverified: on Unix .NET maps
`WriteThrough` to `O_SYNC`, which would make individual writes synchronous even
under NORMAL.

## Crash boundaries

| Crash after | State on disk | Recovery outcome |
|-------------|---------------|------------------|
| `AfterJournalHeaderWrite`, `AfterJournalRecordWrite` | Journal with count `-1`; DB unchanged | Journal deleted, old state kept |
| `AfterJournalSync` | Journal with real count; DB unchanged | Replay (idempotent), old state |
| `AfterDatabasePageWrite` | DB partially updated | Replay restores old state |
| `AfterDatabaseSync`, `BeforeJournalDelete` | DB fully updated, journal present | Replay restores old state (transaction not committed) |
| `AfterJournalDelete` | DB updated, no journal | New state |

The table assumes synchronous != OFF. With OFF, `SyncJournal` is skipped, the
count stays `-1`, and a crash after `AfterDatabasePageWrite` is recovered by
deleting the journal without replay (J5), leaving a torn database.

These points are `PagerCrashPoint` values; tests in
`tests/SatsaviDB.Tests/Durability/PagerCrashInjectionTests.cs`,
`PagerCrashRecoveryTests.cs` and `RollbackJournalDurabilityTests.cs` drive
them.

## Recovery flow

`Pager.SharedLock` -> (journal mode not WAL; also in Off and Memory, as in
SQLite, so a hot journal left by a crashed DELETE-mode writer is never read
around) `RecoverFromJournalIfNeeded`:
1. Return if `<db>-journal` does not exist or another handle holds a
   RESERVED-or-higher lock (`IVirtualFile.CheckReservedLock`).
2. Open read-only; empty file -> delete.
3. Validate header magic and page size; count `<= 0` -> delete.
4. Adopt the journal's page size; check that the count fits in the file.
5. Set `_dbSize` from the header, replay every record into the cache (clean)
   and the database file, increment the recovery counter.
6. **J7.** Sync the database file (`SyncDatabaseAfterPlayback`, skipped only
   with synchronous OFF), then delete the journal. Without the sync a power
   cut after the delete could keep the uncommitted pages that the replay was
   undoing, with no journal left to undo them again (SQLite's
   `pager_playback` syncs for the same reason).

Recovery runs while holding only SHARED. Two connections may both replay the
same journal; replay is idempotent. The database file is not truncated back to
the original size, but the page count in the header bounds what is read.

A shrinking transaction (`Pager.ShrinkImage`) journals every page past the new
end, and `TruncateFileToShrunkImage` cuts the file between the page writes and
the database sync. Until the journal is finalised, replay restores those pages.
The `_pInJournal` bitmap must therefore never forget a page: a second record
would carry changed bytes and win the replay (`BitvecTests`).

In-process rollback (`Pager.Rollback`) calls `PlaybackJournal`, which replays
all complete records even when the count is still `-1`. When the transaction
already wrote the database file (`_dbFileModified`, set by `WriteDirtyPages`;
only a commit that failed after that point), the rollback reopens the disk
journal if a failed finalisation closed it (`ReopenJournalForPlayback`) and
syncs the database after the replay (J7) before deleting the journal. If the
replay or the sync fails, the journal is kept on disk as a hot journal
(`KeepJournalForRecovery`) and the locks are released, so the next reader
recovers it; the connection is poisoned by `CompleteFailedCommit`. A failed
delete also releases the locks and leaves the (idempotent) journal behind.

## Multi-file commits (super-journal)

[ADR-0020](../../adr/0020-attached-database-transactions-and-super-journal.md). When one transaction
wrote two or more files that need a super-journal (`Pager.NeedsSuperJournal`: file database, DELETE,
TRUNCATE or PERSIST, synchronous not OFF, a disk journal was opened) and the main database is a file,
`MultiDatabaseCommit.Commit` (`Storage/Core/MultiDatabaseCommit.cs`) runs:
1. Create `<main>-mj` + 8 random hex digits (`Create|Exclusive|SuperJournal`), write each child
   journal path followed by `\0`, `Sync(Full)` (the first sync also syncs the directory).
   Crash point `AfterSuperJournalSync`.
2. Each child `CommitPhaseOne(superJournal)`: after `IncrementChangeCounter` and before `SyncJournal`
   it writes the trailer at `_journalOff` (`WriteSuperJournalTrailer`, crash point
   `AfterSuperJournalTrailerWrite`), then J3 as usual.
3. Delete the super-journal with a directory sync: **commit point** (crash point
   `AfterSuperJournalDelete`).
4. Each child `CommitPhaseTwo` (J4). A failure here is reported and cleaned up without playback.

Trailer: `SVSUPRJ1`, name length (int32 BE), byte-sum checksum of the name, UTF-8 name, located right
after record `nRec` (`ReadSuperJournalTrailer`). Rules:
- **J8.** A hot journal whose trailer names a missing super-journal is deleted without playback
  (`RecoverFromJournalIfNeeded`); in-process `Rollback` after phase one does the same
  (`IsCommittedBySuperJournal`), keeping the committed pages and page count.
- **J9.** After a playback and journal delete, the super-journal is deleted only when no child journal
  still names it (`DeleteSuperJournalIfUnreferenced`; a child that cannot be opened or read counts as
  naming it, so a live writer's exclusive journal never releases it early).
- In-process playback of a journal with record count -1 that has a trailer uses `_nRec`, so trailer
  bytes are never read as a record.

| Crash after (two journaled files) | Outcome on reopen (either file first) |
|---|---|
| `AfterSuperJournalSync`, any trailer write, first child `AfterJournalSync` | Both unchanged (unsynced journals deleted, J5; synced journal replayed) |
| Any child page write or database sync | Both unchanged (super-journal exists: replay) |
| `AfterSuperJournalDelete`, any `BeforeJournalDelete`/`AfterJournalDelete` | Both committed (J8) |

Tests: `Durability/MultiDatabaseCommitRecoveryTests.cs` (crash points per occurrence, I/O faults on the
super-journal, journals and database syncs, WAL attached file).

## Journal modes

| Mode | Value | Behaviour in code |
|------|------:|-------------------|
| `Delete` | 0 | Default; delete at commit |
| `Persist` | 1 | Zero header at commit |
| `Off` | 2 | `JournalPage` returns immediately; `ROLLBACK` works only because nothing reaches the file before commit (no spill); a failed commit is not undone; hot journals left by other modes are still recovered |
| `Truncate` | 3 | Truncate at commit |
| `Memory` | 4 | `OpenJournal` creates an `InMemoryJournalFile` (`Storage/Pager/InMemoryJournalFile.cs`, 64 KiB chunks, random-access writes); the same header/record format, so `Pager.Rollback` and savepoint playback work; `FinalizeJournal`/`DeleteJournal` never touch the disk for it. A crash during commit can leave the database torn (SQLite's documented contract); no `-journal` ever exists on disk |
| `Wal` | 5 | See [wal.md](wal.md) |

`BTree.SetJournalMode` with the current mode only reports it: every process
opening an existing WAL database already reports `wal`, and confirming it must
not start a write transaction.

## Tests

`tests/SatsaviDB.Tests/Durability/RollbackJournalDurabilityTests.cs`,
`PagerCrashInjectionTests.cs`, `PagerCrashRecoveryTests.cs`,
`StorageRecoveryTests.cs`, `FaultInjectingVfsTests.cs` (role `MainJournal`).

## How to change it

Keep J1-J4 ordering. Any new write to the database file in rollback mode must
happen after `SyncJournal`. Add a `PagerCrashPoint` for any new boundary and
run `tools/durability-gate.ps1`.

## Known issues and risks

- The journal checksum is a plain byte sum with no nonce (`Pager.Checksum`,
  nonce field always 0), so a stale record from an earlier transaction in a
  PERSIST-mode journal is not distinguished by checksum. It cannot be replayed
  because a PERSIST transaction truncates the journal before writing its header
  (`StartJournalForTransaction`).
