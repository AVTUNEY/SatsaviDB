# Connection coordination

**Purpose.** The policy in `src/SatsaviDB/Api/Connection/` that drives the
locks and snapshots of [concurrency-and-locking.md](concurrency-and-locking.md):
when a connection refreshes its schema, and how it enters and leaves the
writer role. Moved here from [../api.md](../api/README.md).

## Schema refresh

`SatsaviConnection.SchemaCoordination.cs`: `RefreshReadSnapshot` runs before
each command execution and in `SatsaviCommand.Prepare`, except inside an explicit transaction or for
`:memory:` (a private memory database cannot receive commits from another
connection, and its own DDL updates its schema synchronously). It acquires a
statement snapshot (SHARED and, in WAL mode, the reader slot; the statement
runs under it), then `SynchronizeWithStorageSnapshot`: WAL compares snapshot
version/sequence, rollback modes compare `Pager.ExternalChangeCount`; on a change
`AdoptStatementSnapshot` reloads inside the statement's own snapshot and keeps it
([ADR-0033](../../adr/0033-load-the-schema-from-one-snapshot.md); see rollback-mode change
detection in [concurrency-and-locking.md](concurrency-and-locking.md)). On a change it invalidates `QueryResultCache` and calls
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

## Writer coordination entry points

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

`AcquireWriterGate` returns a `WalWriterLease`, which counts itself in
`_heldWriterLeases` until disposed (transient leases wrap one). `OwnsWriterRole`
is true while that count is positive or ownership is retained, so it also
covers open-time initialisation, which takes the gate directly; `Wal.Open` uses
it to reconcile `-shm` under a lock the connection already holds.

## Background checkpoints

`DatabaseEnvironment.ScheduleBackgroundCheckpoint` starts at most one worker
per environment. It waits 5 ms to coalesce a commit burst without delaying the
committing thread or holding the writer role, then runs a TRUNCATE checkpoint
on a private connection (which goes through `Wal.Open` like any other opener).
`Busy` is retried every 20 ms (up to busy timeout / 25 times); other failures
are counted and ignored, because checkpoint work is best effort and must never
turn an already committed transaction into an application error.
