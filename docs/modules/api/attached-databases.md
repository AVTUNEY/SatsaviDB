# API layer: attached databases

Part of [the API module doc](README.md). Decisions: [ADR-0017](../../adr/0017-temp-schema-design.md),
[ADR-0020](../../adr/0020-attached-database-transactions-and-super-journal.md).

## Ownership

| State | Owner | Lifetime | Notes |
|---|---|---|---|
| `SatsaviConnection._attachedDatabases` (`List<AttachedDatabase>`) | The connection that ran `ATTACH` | Until `DETACH` or `Close` (`CloseAttachedDatabases`) | Attach order is the list order |
| `AttachedDatabase.Storage` | `AttachedDatabase` | Same | A private `SatsaviConnection` that owns the attached file's `BTree`, VFS, `DatabaseEnvironment`, writer gate and group-commit callback. It never runs SQL; the owning connection's VDBE opens cursors on its B-tree |
| `AttachedDatabase.WriterLease` | `AttachedDatabase` | From the first write join to the end of the transaction (`CommitDatabases`, `RollbackAttachedDatabases`, `EndAttachedAutocommitState`) | The storage connection's retained writer gate |
| `ObservedSchemaCookie`, `CommittingSchemaCookie` | `AttachedDatabase` | Updated after each successful commit that wrote the database | Detects DDL by other connections |

No process-wide state is added. `DatabaseEnvironment` entries of attached files are the storage
connection's own (keyed by path, shared with every other connection to that file).

## Transaction participation

- **Join.** `VdbeExecutor.ExecuteTransaction` (P1 = 0) calls `JoinReferencedAttachedDatabases`, which
  scans the program once for references to attached schemas (`OpenRead`/`OpenWrite` with an
  `aux.name` P4, `CreateBtree` tags) and joins each database in attach order, for writing when any
  reference writes. `ResolveCursorBtree` joins lazily for programs without a `Transaction` opcode.
  `SatsaviConnection.JoinAttachedTransaction`: write joins take the writer lease first
  (`AcquireAttachmentWriterLease`, a no-op for in-memory databases), then `BTree.BeginTrans`, then open
  every savepoint name the main pager holds, then compare the schema cookie (`ResultCode.Schema`,
  "database schema has changed", when another connection changed the schema since this connection
  last saw it; `SchemaReloadRequired` is set).
- **Savepoints.** Statement savepoints (`BeginStatementScope`, `CompleteStatementScope`,
  `AbortStatementScope`) and user `SAVEPOINT`/`RELEASE`/`ROLLBACK TO` (`ExecuteSavepoint`) are applied
  to every attached database in a write transaction.
- **Commit.** Every place that used to commit the main B-tree now calls `CommitDatabases`: autocommit
  `Halt`, `KeepFailedStatementChanges` (OR FAIL), `CommitTransactionDirect`. Read-only participants
  are ended after the writers commit. On failure the attached databases are rolled back here and the
  caller rolls back main, as before.
- **Rollback.** `RollbackTransactionDirect`, `CompleteFailedCommit` and autocommit statement rollback
  call `RollbackAttachedDatabases` before rolling back main.
- **Statement end.** `VdbeApi.EndReadTransactionIfNeeded` ends attached read transactions when the
  statement is top-level (`!NoAutoCommit`) and main is not in a write transaction (a trigger body must
  not end the outer statement's snapshot). `ExitOperation` calls `EndAttachedAutocommitState`, which
  also rolls back and releases a write transaction an aborted autocommit statement left behind (skipped
  after a simulated crash, `_simulatedCrashInCommit`).
- **BEGIN IMMEDIATE/EXCLUSIVE** joins every attached database for writing (`JoinAllAttachedForWrite`).

## Invariants

- **A1.** No attached write happens without the attached file's writer lease (WAL relies on it, L2).
- **A2.** Lock order: main writer gate (taken by the command before compiling), then attached writer
  gates in attach order. Different attach orders on two connections resolve as `Busy` after the busy
  timeout.
- **A3.** An attached database never commits on its own: phase one and phase two run inside
  `MultiDatabaseCommit.Commit` together with every other written database.
- **A4.** A program compiled against an attached schema only writes that database after its cookie
  check passed under the writer lease.

## DETACH and ATTACH

`DetachDatabase` fails with "no such database: X" or "database X is locked" (the database has a read
or write transaction, as SQLite). `AttachDatabase` and `DetachDatabase` clear the plan cache
(`ClearQueryPlanCache`), so a prepared command recompiles. Errors: "database X is already in use",
"too many attached databases - max N" (`ResultCode.TooBig`; SQLite reports `SQLITE_ERROR`).

## Tests

`Concurrency/AttachedDatabaseTransactionTests.cs` (differential scripts against SQLite with reopen,
second-connection visibility, concurrent writers through two main databases, super-journal use,
DETACH), `Durability/MultiDatabaseCommitRecoveryTests.cs`, `Sql/AttachedSchemaNameResolutionTests.cs`,
`Execution/ExecutionStateReuseTests.ReexecutedAttachedRead_*`.

## Known issues and risks

- `SAVEPOINT` outside a transaction does not start one (main database too; not specific to ATTACH).
