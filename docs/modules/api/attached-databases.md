# API layer: attached databases

Part of [the API module doc](README.md). Decisions: [ADR-0017](../../adr/0017-temp-schema-design.md),
[ADR-0020](../../adr/0020-attached-database-transactions-and-super-journal.md).

## Ownership

| State | Owner | Lifetime | Notes |
|---|---|---|---|
| `SatsaviConnection._attachedDatabases` (`List<AttachedDatabase>`) | The connection that ran `ATTACH` | Until `DETACH` or `Close` (`CloseAttachedDatabases`) | Attach order is the list order |
| `AttachedDatabase.Storage` | `AttachedDatabase` | Same | A private `SatsaviConnection` with `StorageOnly = true` that owns the attached file's `BTree`, VFS, `DatabaseEnvironment`, writer gate and group-commit callback. It never runs SQL and loads no schema (`LoadSchemaAndStatistics` and `ReloadMainSchema` return early); its snapshot synchronization only counts changes in `StorageGeneration`. The owning connection's VDBE opens cursors on its B-tree |
| `ObservedStorageGeneration`, `SchemaReloadRequired` | `AttachedDatabase` | Per statement / join | Detect data or schema changes by other connections |
| `AttachedDatabase.WriterLease` | `AttachedDatabase` | From the first write join to the end of the transaction (`CommitDatabases`, `RollbackAttachedDatabases`, `EndAttachedAutocommitState`) | The storage connection's retained writer gate |
| `ObservedSchemaCookie`, `CommittingSchemaCookie` | `AttachedDatabase` | Updated after each successful commit that wrote the database | Detects DDL by other connections |

No process-wide state is added. `DatabaseEnvironment` entries of attached files are the storage
connection's own (keyed by path, shared with every other connection to that file).

## Schema of an attached database

`LoadAttachedSchema` loads the file's catalog into the owning connection's `DatabaseSchema` under the
schema name (`LoadSchema(schemaName)`, same row passes as main: tables, indexes, autoindexes, views,
triggers; `ReadCatalogRows` reads `"aux".satsavi_master`). The cookie is read before and after the load
and the load repeats until they agree. The same snapshot reads the database's `satsavi_stat1`
(`LoadPersistedStatistics(schemaName)`). FTS5, fts5vocab and R-tree tables load like in main; their
caches are marked stale when another connection's commit is observed (`RebaseAttachedLogicalState`,
`DatabaseSchema.MarkVirtualTablesStale(schema)`).

- **Statement start.** `RefreshReadSnapshot` refreshes main, then `RefreshAttachedSnapshots`: for each
  attached file database without a transaction, the storage connection takes the statement snapshot
  (`RefreshReadSnapshot` on it); when its `StorageGeneration` moved, a changed cookie reloads that schema
  (`ReloadAttachedSchema`, clears the plan cache) and an unchanged cookie only marks its indexes stale
  (`RebaseAttachedLogicalState`). Skipped inside explicit transactions and for in-memory databases.
- **Join.** `JoinAttachedTransaction` synchronizes the storage snapshot (`SynchronizeAttachedStorage`)
  after `BeginTrans`, so a join inside an explicit transaction sees changes too.
- **Failed DDL.** `RestoreSchemaAfterFailedDdl` also reloads every attached schema.
- **Routing.** The executor finds the B-tree from the object: table cursors from the `schema.name` P4 tag
  (`SchemaRouting.EmitOpenTable` in every compiler that opens a table), index cursors and
  `CreateBtree P3=1` from `IndexInfo.Schema` (the P4 is the index key), `ReadCookie`, `SetCookie`,
  `Destroy` and `Clear` from a schema-name P4 (`SchemaRouting.EmitDatabaseOp`), persistent index loads
  from `BtreeForSchema(index.Schema)` or the cursor's B-tree. The next-rowid cache is keyed by root page
  and used only for main cursors. Virtual-table cursors carry `schema.name` too, and their content rows
  go to the content table's B-tree (`SatsaviConnection.VirtualTableContent`).
- Per database, as in SQLite: `satsavi_sequence` (AUTOINCREMENT), `satsavi_stat1` (ANALYZE) and the content
  tables of FTS5/R-tree tables live in the database of the table they serve. Integrity check covers main only.

Name lookup: unqualified names search main, then attached databases in attach order; views and
triggers are fixed to their own schema ([../compiler/schema.md](../compiler/schema.md)).
`pragma_table_info(t[, schema])` follows the same order.

## TEMP database

`temp` is an `AttachedDatabase` over a private `:memory:` storage connection, created on first reference
by `CreateTempDatabase` (reached through `DatabaseSchema.EnsureTempSchema` from DDL compilation and
`SchemaQualifier`; the connection is the schema's `TempSchemaOwner`). The attached list is allocated on
the first ATTACH or temp object, so a connection that never attaches pays nothing. It gets the
catalog tables `temp.satsavi_master` and `satsavi_temp_master` (`AddCatalogTables`), comes first in the
search order, is listed as seq 1, is not counted by `MaxAttached`, cannot be detached and is disposed
with the connection. Temp triggers on main tables are stored in temp and keyed by the table's schema
(`TriggerInfo.TableSchema`). [ADR-0021](../../adr/0021-schema-namespaces-name-search-order-and-temp.md).

## Transaction participation

- **Join.** `VdbeExecutor.ExecuteTransaction` (P1 = 0) calls `JoinReferencedAttachedDatabases`, which
  scans the program once for references to attached schemas (`OpenRead`/`OpenWrite` with an
  `aux.name` P4, `CreateBtree` tags, `OpenIndex`/`ReopenIdx` keys, `ReadCookie`/`SetCookie`/`Destroy`/
  `Clear` schema operands, `IdxInsert`/`IdxDelete` on an attached index cursor) and joins each database in
  attach order, for writing when any reference writes. `ResolveCursorBtree` joins lazily for programs without a `Transaction` opcode.
  `SatsaviConnection.JoinAttachedTransaction`: write joins first drop the statement SHARED lock taken at
  statement start (otherwise two writers deadlock: one holds SHARED and waits for the gate, the other holds
  the gate and waits for EXCLUSIVE), then take the writer lease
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

`ATTACH expr AS name` evaluates the file name expression at run time (`CompileAttach` compiles it into a
register; a bare identifier is taken as text, as SQLite). `:memory:` and `''` open a private in-memory
database (`SatsaviConnection(":memory:")`, its own `MemStore`; SQLite uses a temporary file for `''`,
which behaves the same). Other names are resolved with `Path.GetFullPath`, recorded in
`DatabaseSchema.RegisterSchema(name, file)` and shown by `PRAGMA database_list` (`seq` 0 main, 1 temp
when it exists, then 2, 3, ... in attach order, renumbered after DETACH; `file` empty for memory
databases; main's file is `DatabaseSchema.MainFile`). Paths are canonical, symbolic links resolved like
SQLite (`CanonicalFilePath.Resolve`: `realpath` on Unix, `Path.GetFullPath` on Windows).
`DetachDatabase` fails with "cannot detach database main", "no such database: X" or "database X is
locked" (the database has a read or write transaction, as SQLite). ATTACH and DETACH inside a
transaction are allowed, as in SQLite. `AttachDatabase` and `DetachDatabase` clear the plan cache
(`ClearQueryPlanCache`), so a prepared command recompiles. Errors: "database X is already in use",
"too many attached databases - max N" (`ResultCode.TooBig`; SQLite reports `SQLITE_ERROR`).

## Tests

`Sql/AttachedSchemaObjectTests.cs` (indexes, UNIQUE, triggers and views per schema, DDL on both
schemas, reattach, DDL by another connection), `Concurrency/AttachedDatabaseTransactionTests.cs`
(differential scripts against SQLite with reopen,
second-connection visibility, concurrent writers through two main databases, super-journal use,
DETACH), `Durability/MultiDatabaseCommitRecoveryTests.cs`, `Sql/AttachedSchemaNameResolutionTests.cs`,
`Execution/ExecutionStateReuseTests.ReexecutedAttachedRead_*`, `Sql/AttachedAutoincrementDifferentialTests.cs`,
`Sql/AttachedVirtualTableDifferentialTests.cs`, `Sql/AttachedAnalyzeDifferentialTests.cs` (AUTOINCREMENT, FTS5,
R-tree and ANALYZE in attached and temp databases, against SQLite, with re-attach and direct reopen).

## Known issues and risks

- `SAVEPOINT` outside a transaction does not start one (main database too; not specific to ATTACH).
- Not supported in attached databases: `PRAGMA aux.integrity_check` (the plain check covers main only;
  SQLite checks every database).
