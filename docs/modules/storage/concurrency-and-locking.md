# Concurrency and locking

**Purpose.** Guarantees one writer per database across threads and processes,
lets readers proceed on consistent snapshots, batches FULL-durability WAL
commits behind one fsync, and decides when cached pages must be discarded.

**Folder / namespace.** `src/SatsaviDB/Storage/Concurrency/`
(`WriterAdmissionQueue`, `GroupCommitCoordinator`, namespace
`SatsaviDB.Storage.Concurrency`), `src/SatsaviDB/Storage/Core/DatabaseEnvironment.cs`,
file locks in `Storage/VirtualFileSystem/DefaultVfs.cs`, `-shm` locks and
slots in `Storage/Wal/WalIndexFile.cs`. The policy that drives them lives in
`Api/Connection/SatsaviConnection.WriterCoordination.cs`.

**Depends on / used by.** `SatsaviConnection` calls `DatabaseEnvironment`;
`Pager` calls `IVirtualFile.Lock` and `Wal`.

## Lock inventory

| Lock | Scope | Implementation | Held by |
|------|-------|----------------|---------|
| Writer ticket | Threads in this process, per database path | `WriterAdmissionQueue` (FIFO tickets, `Monitor`) | Writer gate, group-commit leader |
| Cross-process writer lock | All processes, per database | `<db>-shm.writer-lock`: process `SemaphoreSlim` (`WalIndexFile.ProcessLocks`) then `flock(LOCK_EX)` / `FileStream.Lock` | Writer gate, group-commit leader, checkpoint (try only) |
| Coordination lock | All processes, per database | `<db>-shm.coord-lock`, same mechanism | Briefly inside `WalIndexFile.TryStage/TryPublish/TryPromote*/ClearStaged/Publish` |
| Database file lock | All handles | `DefaultFile.Lock`: `FileLockTable` (in-process) + `CrossProcessFileLock` (`<db>.lock*`) | Pager |
| WAL index RW lock | One `Wal` instance | `ReaderWriterLockSlim _indexLock` | `Wal.Read` (read), writes/refresh/checkpoint (write) |
| Group-commit gate | Per environment | `lock (_gate)` and per-batch `Monitor` | `GroupCommitCoordinator` |

### Database file lock levels

`LockType`: None < Shared < Reserved < Pending < Exclusive. `FileLockTable`
grants Shared unless Pending or Exclusive is held; Reserved unless Reserved or
Exclusive is held; Exclusive only when this is the sole Shared holder.
`DefaultFile.Lock` raises RESERVED to EXCLUSIVE through PENDING, as SQLite
does: it takes PENDING first and keeps it when EXCLUSIVE fails because readers
are still active, so new readers get `Busy` while existing ones drain and a
retrying writer cannot be starved. PENDING is released by `Unlock` (commit,
rollback, or `Pager.Begin` giving up on `BEGIN EXCLUSIVE`, which drops RESERVED
too and returns the pager to the reader state, as SQLite does). On
Unix `CrossProcessFileLock` maps Shared to `flock(LOCK_SH)` on `<db>.lock`,
Pending to `LOCK_EX` on `<db>.lock.pending`, Reserved to an exclusive open of
`<db>.lock.writer` (`CrossProcessWriterTable`), and Exclusive to `LOCK_EX` on
`<db>.lock` after dropping the shared lock. On Windows it uses byte-range
locks: byte 0 Reserved, byte 1 Pending, 256 shared slots from byte 2. Each
handle starts probing the shared slots at a different index
(`_nextSharedSlot`) and tries all of them, because `FileStream.Lock` treats
overlapping ranges of separate handles as conflicting even for two readers.

On Unix, .NET takes an implicit `flock(LOCK_SH | LOCK_NB)` when a
`FileStream` is opened for writing with a sharing mode other than `None`, and
throws when it cannot. `CrossProcessFileLock` therefore opens `<db>.lock` and
`<db>.lock.pending` with `open(2)` (`OpenUnlockedDescriptor`; a missing file
is created through `FileStream` first), as `WalIndexFile.PersistentByteLock`
does for its lock files. With `FileStream` handles, two connections opened at
the same time each kept a shared lock on `.pending` and failed the other's
PENDING probe in `TryAcquireShared` until the busy timeout, and an open while
another connection held PENDING or EXCLUSIVE failed in `DefaultVfs.Open` with
`Busy` without any retry (`ConcurrentOpenTests`).

| Actor | Rollback mode | WAL mode |
|-------|---------------|----------|
| Reader | SHARED from `Pager.SharedLock` to `CommitPhaseTwo` or `ReleaseIdleReadSnapshot` | SHARED plus a `-shm` reader slot |
| Writer | RESERVED at `Pager.Begin`; EXCLUSIVE at `CommitPhaseOne` (or at begin when `Begin(exclusive: true)`) | No database-file lock; serialized by the writer gate |
| Checkpoint | n/a | RESERVED, then try the `-shm` writer lock with zero timeout |
| Backup | EXCLUSIVE | EXCLUSIVE |

## Invariants

- **L1. Lock order**: writer ticket -> cross-process writer lock -> database
  RESERVED -> database EXCLUSIVE. Coordination lock and `Wal._indexLock` are
  leaves (nothing else is acquired while holding them). Enforced by
  `SatsaviConnection.AcquireWriterGate` and `DatabaseEnvironment.FreezeWriters`
  (ticket first, released on failure), and `Pager.Begin`/`CommitPhaseOne`.
  `Wal.Checkpoint` holds RESERVED and only *tries* the writer lock
  (`AcquireWriter(0, ...)` -> `Busy`), so it cannot invert L1. Attached gates follow main's ([A2](../api/attached-databases.md)).
- **L2. One writer per database in WAL mode** comes from the writer gate, not
  the file lock (`Pager.Begin` skips RESERVED when `_wal != null`: a RESERVED
  lock would be held until phase two and keep the next writer from staging into
  the same group-commit batch).
- **L3. Every file database goes through the writer gate**, in both journal
  modes: `SatsaviConnection.EnterWriterGate` returns a no-op only for
  `:memory:`.
- **L4. Rollback publication excludes readers.** `CommitPhaseOne` requires
  EXCLUSIVE before writing the main file.
- **L5. A timed-out writer cannot block the queue.** `WriterAdmissionQueue`
  records abandoned tickets and `AdvancePastAbandoned` skips them.
- **L6. Staged commits from a live foreign process block staging.**
  `WalIndexFile.TryStage` fails if the staged owner pid is alive; a dead
  owner's staged header is cleared.

## Writer admission (per statement or explicit transaction)

`SatsaviConnection.AcquireWriterGate`:
1. `DatabaseEnvironment.AcquireWriterTurn(busyTimeout)` (FIFO; `Busy` on
   timeout).
2. `AcquireCrossProcessWriter()` with zero timeout, retried every 1-5 ms until
   the busy timeout, then `Busy` ("another process owns this database's
   writer role").
3. `ApplyWalBackpressure` (checkpoint Truncate while frames >= `WalMaxFrames`).
4. `DatabaseEnvironment.Attach(btree)`: `BTree.RefreshWriterSnapshot` (adopts
   staged frames); returns "logical rebase required" if the WAL advanced
   externally or a different connection wrote last; marks the begin cache-safe
   only when the same connection wrote last and it is the only reference.
5. Autocommit WAL writer, begin not cache-safe, no open transaction: runs the full cache refresh that
   `BTree.BeginTrans` would run before the schema cookie check and marks the begin cache-safe
   (`BTree.RefreshWriterCacheBeforeBegin`), so page 1 is read once. The role is held until commit, so no
   writer changes content in between; a snapshot move still clears the cache (`AcquireStatementSnapshot`).
   The next `BeginTrans` (read or write) or the end of the lease (`EndWriterTurn`) clears the mark.
The lease is retained for explicit transactions (`_writerOwnership`, released
at COMMIT/ROLLBACK or when `BEGIN` fails) and released at the end of every
autocommit statement otherwise, DDL included (`TransientWriterLease`;
[ADR-0013](../../adr/0013-writer-role-release-and-journal-durability.md)).
Nothing depends on DDL retention: a re-entering writer rebases through `Attach` and the schema check
below, and its own DDL is recorded (`ObserveOwnSchemaCookie`) before the lease is disposed.

## Group commit

`SatsaviConnection.CommitWalGroup` (installed via `Pager.ConfigureWalGroupCommit`)
runs after `Wal.StageCommit` in FULL/EXTRA:
- If another live process is registered in `-shm`
  (`Wal.HasLiveForeignProcess`), it fsyncs and promotes its own staged commit
  while still holding the writer role (direct commit).
- Otherwise it releases the writer role, then `GroupCommitCoordinator.Commit`:
  the first arrival becomes leader of a new batch; later arrivals join until
  `GroupCommitMaxBatchSize` (default 64, clamped 1-4096). The leader spins for
  the collection window (`GroupCommitDelayMilliseconds`, default -1 = adaptive:
  0, 100 or 500 microseconds for <2, 2-7, >=8 waiting writers), then
  `DatabaseEnvironment.FreezeWritersUnlessPromoted`: it queues for the writer
  role (FIFO) but stops waiting once the published head covers its frame
  (`Wal.PublishedCovers`, polled every 1 ms). It closes the batch and runs
  `SynchronizeAndPromoteBatch`: with the role, `Wal.SynchronizeAndPromoteLatest`
  (one fsync, promote newest staged state, verify it covers the leader's
  frame); without it, it promotes nothing itself and only re-queues if an
  own-process staged state is still pending. Followers get the same result.
  Each participant then calls `Wal.ObservePromotedBatch`.
- A connection that takes the writer role for an explicit transaction first
  completes a pending own-process staged batch
  (`DatabaseEnvironment.Attach(promotePendingCommits: true)` ->
  `Wal.PromotePendingStagedBatch`: WAL `Sync(Full)`, then
  `TryPromoteLatestStaged`). So a commit never waits for the whole
  transaction of the writer queued behind it
  ([ADR-0004](../../adr/0004-storage-ordering-fixes.md)).

## Multi-process coordination

- `DatabaseEnvironment.Acquire` registers the process in one of 64 `-shm`
  process slots (`WalIndexFile.RegisterProcess`); `Release` frees it.
- Liveness of a slot owner is `Process.GetProcessById(pid).HasExited`
  (`WalIndexFile.IsProcessAlive`); slots of dead processes are reclaimed by
  CAS on the pid field.
- 64 reader slots are shared by every open read snapshot in every process;
  the 65th concurrent reader gets `Busy` ("no shared WAL reader slots are
  available").

## Snapshot visibility and refresh

| Mode | When refreshed | Mechanism |
|------|----------------|-----------|
| WAL reader | Each statement (`AcquireStatementSnapshot`, before compilation) or read transaction (`BTree.BeginTrans`) | `Wal.RefreshSnapshot` compares the published sequence; on change the B-tree trips cursors and clears the whole page cache; reader slot registered at `Pager.SharedLock`, then the snapshot is re-validated and re-taken if a commit or checkpoint moved it in between (wal.md W9, W10) |
| WAL writer | Writer gate (`DatabaseEnvironment.Attach`) | Adopts staged state; invalidates only changed pages when none is pinned |
| After group commit | `ObservePromotedBatch` | If the batch included later frames, `BTree.RequireSnapshotCacheRefresh` forces a full reload next time |
| Rollback | Every `Pager.SharedLock` | `_fileReadEpoch++`; clean pages re-read on next access; header change detection below |
| `:memory:` | Never | Cache is the database; clearing it would discard the database (`BTree.RefreshReadSnapshot` returns early) |

The WAL snapshot carries the committed database size, so a refresh that moved
the snapshot also resets `BtShared.NPage` from the pager before anything else;
otherwise newly allocated root and overflow pages would look out of range. A
reader whose snapshot moved discards the whole B-tree page cache rather than
only the pages of the latest WAL delta: a changed leaf can depend on a
separator or sibling image from an earlier publication, and keeping those
retained stale traversal paths under sustained concurrent commits. Only the
same-writer path (`DatabaseEnvironment.Attach` marking the begin cache-safe)
keeps the cache.

### Rollback-mode change detection ([ADR-0012](../../adr/0012-rollback-mode-change-detection.md))

SQLite's scheme: every rollback-mode commit that changed a page increments the
header change counter (offset 24) and copies it to version-valid-for (offset
92) (`Pager.IncrementChangeCounter`, called by `CommitPhaseOne` after EXCLUSIVE
is held and before `SyncJournal`; page 1 is journalled first like any page).
Each `Pager.SharedLock` without a WAL compares header bytes 24-43 (change
counter, page count, freelist head and count, schema cookie) with the copy it
kept (`DetectExternalDatabaseChange`); after its own commit the pager keeps the
bytes it wrote (`RememberCommittedFileVersion`), so only other writers count.
A difference, or a hot-journal replay, increments `Pager.ExternalChangeCount`
and sets the snapshot-moved flag that `BTree.BeginTrans` and
`AcquireStatementSnapshot` consume to drop page 1, re-read `NPage` and clear
the cache. Clean data pages are still re-read once per lock epoch, so a writer
that does not bump the counter (an older build) still cannot serve stale rows.

`BTree.AcquireStatementSnapshot` takes SHARED (and in WAL mode the reader
slot) at statement start (`AcquireStatementReadLock`) and the statement runs
under that same lock.
`SatsaviConnection.SynchronizeWithRollbackSnapshot` compares
`ExternalChangeCount` with `_observedExternalChangeCount`; on a change it
reloads the schema when the cookie moved, otherwise rebases logical state.
Schema reload runs bypassed commands that end the read transaction, so the loop
re-acquires the snapshot and checks again (at most 100 rounds, then `Busy`);
the statement compiles against a schema read under the lock it executes in.
The same check runs at the writer gate (`ReloadSchemaForWriter`) and right
after `BEGIN` (`SynchronizeExplicitTransactionSnapshot`, also for WAL, where a
deferred `BEGIN` previously kept a stale schema). A SHARED lock left behind by
a statement that never ran (compile error) is released by
`SatsaviConnection.ExitOperation` outside explicit transactions.

## Connection coordination

Policy code in `src/SatsaviDB/Api/Connection/`, moved here from
[../api.md](../api/README.md) because it drives the locks above.

### Schema refresh

`SatsaviConnection.SchemaCoordination.cs`: `RefreshReadSnapshot` runs before
each command execution, except inside an explicit transaction or for
`:memory:` (a private memory database cannot receive commits from another
connection, and its own DDL updates its schema synchronously). It acquires a
statement snapshot (SHARED and, in WAL mode, the reader slot; the statement
runs under it), then `SynchronizeWithStorageSnapshot`: WAL compares snapshot
version/sequence, rollback modes compare `Pager.ExternalChangeCount`; both loop
until the re-acquired snapshot is unchanged (see
rollback-mode change detection above). On a change it invalidates `QueryResultCache` and calls
`ReloadSchemaIfCookieChanged`: when the cookie differs from
`_observedSchemaCookie`, `Schema.ResetMainSchema`, `ClearQueryPlanCache`,
`LoadSchema`, `LoadPersistedStatistics`; otherwise `RebaseLogicalStorageState`
(clears rowid and FTS caches, marks persistent and FTS indexes stale). The
writer gate (`ReloadStorageForWriter` → `ReloadSchemaForWriter`) and
`BeginTransactionDirect` (`SynchronizeExplicitTransactionSnapshot`) run the
same check, so a write or transaction right after another connection's DDL
compiles against the new schema
(`SchemaPersistenceTests.SecondConnectionWrite_AfterRemoteDdl_UsesNewSchema`,
`RollbackModeChangeDetectionTests`). Failed or rolled-back DDL reloads through
`RestoreSchemaAfterFailedDdl` ([../compiler/statements.md](../compiler/statements.md)).
Persistent indexes are materialised lazily by `EnsurePersistentIndexCurrent`
(`PersistentIndexStore.Load`). Own DDL calls `ObserveOwnSchemaCookie` to avoid
reloading its own change.

### Writer coordination entry points

`SatsaviConnection.WriterCoordination.cs`:

| Entry point | Caller | Effect |
|---|---|---|
| `EnterWriterGate(attachSharedStorage)` | `SatsaviCommand` execute methods | Acquire gate; transient lease outside a transaction (released when the statement or its reader ends), retained inside one |
| `RetainWriterGate` | `BeginTransactionDirect` for Immediate/Exclusive | Acquire and keep until commit/rollback |
| `AcquireWriterGate` | both above | `DatabaseEnvironment.AcquireWriterTurn` (in-process queue), `AcquireCrossProcessWriter` with busy-timeout retry, then `ApplyWalBackpressure` |
| `ApplyWalBackpressure` | `AcquireWriterGate` | Truncate checkpoints until `WalFrameCount < WalMaxFrames` or busy timeout |
| `YieldWriterOwnership` | `ExecuteReader`, `BackupDatabase` | Drop retained ownership when not in a transaction; a safety net, since none remains outside a transaction |
| `CommitWalGroup` | B-tree group-commit hook | Releases writer, then batches WAL sync via `DatabaseEnvironment.CoordinateGroupCommit` |
| `AutoCheckpointWalIfNeeded` | `CommitTransactionDirect` | Passive checkpoint, or schedule background checkpoint |

## Process-wide state

| Field | Key | Holds | Cleared / lifetime | Cross-connection effect |
|-------|-----|-------|--------------------|-------------------------|
| `DatabaseEnvironment.Environments` (+ `RegistryGate`) | `DatabasePathKey.For(dataSource)`, `Ordinal` (see below) | Writer queue, group-commit coordinator, writer `WalIndexFile`, process registration, last writer, background-checkpoint state | Removed when the reference count reaches 0 (`Release`) | Shared by all connections to the path in the process, whatever VFS they use; never created for `:memory:` |
| `FileLockTable._table` | Path string exactly as given to the VFS, `Ordinal` | In-process lock state | Never removed | Only handles that spell the path identically see each other |
| `CrossProcessWriterTable.Entries` | `<db>.lock.writer` full path | RESERVED owner + open stream | Removed on release | Per process |
| `CrossProcessFileLock._nextSharedSlot` | - | Round-robin start for shared-slot probing | Never | Harmless counter |
| `WalIndexFile.ProcessLocks`, `PersistentByteLock.Handles` | `DatabasePathKey.For(lock-file path)`, `Ordinal` | See [wal.md](wal.md) | | |

**Path keys.** `DatabasePathKey.For` (`Storage/Core/DatabasePathKey.cs`)
returns the full path, upper-cased only where the file system ignores case:
always on Windows, on macOS when `pathconf(dir, _PC_CASE_SENSITIVE)` is not 1,
never elsewhere (Linux case-folding directories are not detected). Two
spellings of one file therefore share an environment, and two files that
differ only in case never do; sharing one would put both databases behind the
first path's writer lock file and let another process write the second
concurrently.

## Tests

`tests/SatsaviDB.Tests/Concurrency/WriterAdmissionQueueTests.cs`,
`GroupCommitCoordinatorTests.cs`, `MultiProcessSafetyTests.cs` (uses
`tools/SatsaviDB.MultiProcessProbe`), `TransactionIsolationAndLockingTests.cs`,
`TransactionModelHardeningTests.cs`, `ExplicitTransactionTests.cs`,
`TransactionTests.cs`, `RollbackModeChangeDetectionTests.cs`,
`WriterRoleReleaseTests.cs`, `WalWriterCacheRefreshTests.cs`, `ConcurrentOpenTests.cs` (16 threads opening and
writing a new or existing file), `WalSnapshotRetakeSchemaTests.cs` and
`ScriptSnapshotRefreshTests.cs` (races forced through `SharedLockHookVfs`, a
test VFS that runs an action before a chosen SHARED lock of the main file).

## How to change it

Preserve L1. Run the concurrency tests, `tools/storage-soak.ps1` (seeded
multi-process writers/readers/checkpoints and hard-kill campaigns), and
`tools/hardening-campaign.ps1` for transaction-model differential testing.

## Known issues and risks

- `FileLockTable._table` is still keyed by the path exactly as given, so two
  spellings of one file on a case-insensitive file system do not see each
  other's in-process locks (the cross-process `flock`/byte-range locks still
  conflict).
- A COMMIT that fails with `Busy` while waiting for EXCLUSIVE keeps PENDING
  until the transaction is retried or rolled back, so readers stay blocked in
  the meantime (SQLite behaves the same way).
- A group-commit leader still waits for the writer role (or for another
  writer to promote its frames) while an autocommit statement of the next
  writer runs; only explicit transactions promote pending batches on entry.
- Unverified: pid reuse makes `IsProcessAlive` treat a crashed process's slot
  (process, reader or staged owner) as live.
