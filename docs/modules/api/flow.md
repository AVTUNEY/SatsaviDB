# API layer: flow

Part of [the API module doc](README.md).

**Open** (`SatsaviConnection.Lifecycle.cs`, `Open`): parse connection string
(`ParseDataSource`: bare path, `Data Source=`, `DataSource=`, optional quotes;
empty means `database.satsavi`) then `OpenStorage` (VFS choice: factory, else
`CountingVfs(new DefaultVfs())`, or `MemoryVfs.Instance` for `:memory:`;
registers it as default in `VfsRegistry`) then `BTree.Open`, cache size,
`DatabaseEnvironment.Acquire` (file DBs; keyed by full path), group-commit
callback, busy timeout, `ValidateAndInitializeStorage` (SHARED lock and
header check; an empty file is initialized by one empty write transaction
taken under the writer gate after the SHARED lock is dropped, and re-checked
there, so concurrent openers queue instead of deadlocking), read schema cookie,
`LoadSchemaAndStatistics`, optional `PRAGMA integrity_check`.
`LoadSchemaAndStatistics` reads everything from one snapshot (ADR-0033) and sets `_loadingSchema`, so the internal commands it
runs acquire a snapshot without synchronizing the schema; otherwise another
connection's DDL seen by one of them reloaded the schema inside the load and
the outer load then failed with "duplicate table" (`ConcurrentOpenTests`,
`WalSnapshotRetakeSchemaTests.DdlCommittedWhileOpenLoadsSchema_*`). Any
non-critical failure runs `CleanupFailedOpen`; non-`SatsaviException`s are
wrapped as `ResultCode.IoErr` with `Operation = "open"`.

**Execute** (`SatsaviCommand`): `EnterOperation` then, if
`RequiresWriterOwnership()`, `EnterWriterGate`; then `EnsureCompiled` calls
`SatsaviConnection.RefreshReadSnapshot` and recompiles if another connection changed the schema or this
connection's `PlanGeneration` moved since the command was prepared (`ClearQueryPlanCache` increments it
after this connection's own DDL, schema reloads and maintenance ops);
`Prepare` uses the per-connection plan cache unless the statement writes data
(`SatsaviConnection.Preparation.cs`, `PrepareWithPlanCache`). The public
`SatsaviCommand.Prepare` first takes an operation lease and runs the same
`RefreshReadSnapshot` (`RefreshSnapshotForCompilation`), so it compiles against
another connection's newer schema instead of failing with `no such table`
(SQLite re-reads the schema the same way); `ExitOperation` releases the idle
snapshot it acquired (`WalCrossConnectionRefreshTests.Prepare_*`). `ExecuteNonQuery`
first tries three shortcuts: TCL (`TryExecuteTclDirectNonQuery`),
`PRAGMA cache_size` (`TryExecutePragmaDirectNonQuery`) and multi-statement
scripts (`TryExecuteScriptNonQuery`). After success,
`InvalidateCachesAfterExecution` clears FTS caches after data writes, and after
DDL records the own schema cookie (`ObserveOwnSchemaCookie`; the compiler has
already applied the DDL to the in-memory schema, so the next statement must not
discard and reload it) and clears plan caches.

**Dispose** (`Dispose`): JSON document cache, `Close` (disposes the active
transaction, i.e. rolls back; releases writer ownership; closes the B-tree;
releases the environment), plan cache. Closing is best-effort: an explicit
`Rollback()` reports failures to the caller, while transaction disposal inside
`Close` records and suppresses them so the remaining handles and process locks
are still released. Cleanup failures are reported as
`SatsaviDiagnosticKind.CleanupFailed`, never thrown.

### Statement classification

The writer gate is taken before compilation (compiling DDL mutates the
in-memory schema, and a program must be compiled after the writer's snapshot
refresh), so the command classifies its text first and caches the result per
`CommandText` (`StatementClassifier.Classify`, `StatementTraits`). The first
keyword after whitespace and comments selects the statement kind exactly as
`Parser.ParseStatement` dispatches; `WITH` statements and scripts are parsed
(`Parser.ParseAll`) and classified from the AST (`ClassifyStatement`), traits
OR-ed over all statements. `DataWrite` (INSERT/REPLACE/UPDATE/DELETE, any
conflict clause, WITH-prefixed) and `SchemaWrite` (CREATE/DROP/ALTER) take the
gate; a pure `DataWrite` uses a transient lease, anything with `SchemaWrite`
retains it. `PlanAffecting` (DDL, PRAGMA, ANALYZE) and `DataWrite` drive
`InvalidateCachesAfterExecution`. ANALYZE, REINDEX, VACUUM and PRAGMAs that store
a value take the gate like DDL (`MaintenanceStatementCoordinationTests`). Tests:
`Concurrency/WriterStatementFormConcurrencyTests.cs` (each form, four
connections, no lost updates, `integrity_check`).

### Parameter binding

`ParameterSlotMap.Build` scans the command text once per `CommandText` (skipping
strings, quoted identifiers and comments, stopping at `;`) and numbers slots
exactly like `Parser.ParsePrimary`: `?` next, `?NNN` explicit, a name its slot
from first use (`Parser._namedVariables`). The two must stay in step.
`SatsaviCommand.BindParameters` binds explicit/`?NNN`/named parameters first,
then fills the rest positionally, then binds NULL to every unbound slot so no
value survives from an earlier execution. Plan-cache keys are the SQL text
exactly as given (`SatsaviConnection.BuildPlanCacheKey`): spelling and
whitespace change result names, so two spellings never share a plan
(`Execution/QueryPlanCacheTests.CacheKey_*`). Write statements never reach the
plan cache, so no extracted-literal slot can collide with a user slot.
Tests: `Sql/ParameterBindingDifferentialTests.cs` (vs Microsoft.Data.Sqlite and
raw slot numbering).

### Ownership and disposal

- Caller owns connection, command, reader, transaction. Parameters are plain
  objects (no disposal).
- `SatsaviConnection.CreateCommand` allocates a new command; commands are not
  pooled. `Dispose` is idempotent, releases the reader, lease, writer gate and
  compiled statement, and leaves the object permanently disposed, so a stale
  reference always throws `ObjectDisposedException` (ADR-0010). The parameter
  collection is created on first access and is not cleared by `Dispose`.
- A command reuses one `SatsaviDataReader` instance across executions
  (`_cachedReader`, `Rebind`). Re-executing a command or changing
  `CommandText`/`Connection` disposes the previous reader.
- Compiled statements are rented from and returned to the static
  `StatementPool` (`ReleaseCompiled`).

### Schema and writer coordination

Cross-connection schema refresh (`SatsaviConnection.SchemaCoordination.cs`) and
writer admission (`SatsaviConnection.WriterCoordination.cs`) are described with
the storage locks they drive in
[storage/connection-coordination.md](../storage/connection-coordination.md).

**Schema load** (`SatsaviConnection.SchemaLoad.cs`, `LoadSchema(schemaName)`; attached databases load
into the same `DatabaseSchema` under their name, [attached-databases.md](attached-databases.md)): reads all
`satsavi_master` rows with a bypassed command, then loads tables (plain rows
need `rootpage > 0`; `CREATE VIRTUAL TABLE` rows are rebuilt with
`SchemaObjectFactory.CreateVirtualTable`), then indexes, then UNIQUE
autoindexes (entries rebuilt by a table scan), then views, then triggers.
Column and type names that repeat during one load share strings through a
`SchemaStringCache` local to that load, so arbitrary user identifiers are not
retained process-wide.
Persistent indexes (`rootpage > 0`) are only marked stale at open; their
entries are read from the b-tree on demand (diagnostics, ANALYZE, seeks).
Legacy `rootpage = 0` indexes are rebuilt by a scan when they are plain column
indexes and dropped from memory otherwise (expression/partial indexes were
never persisted). View rows written by older builds carry an unused root page;
it is ignored, and a view row whose SQL does not parse is skipped because
older builds ignored view rows entirely. Every other malformed or duplicate
row fails the open with `Corrupt`. Unknown row types are ignored
(`SchemaCorruptionTests`). Catalog format: ADR-0005.

### Error reporting

- `AcquireWriterGate`: only a `Busy` from `AcquireCrossProcessWriter` becomes
  "another process owns this database's writer role"; the WAL hard-limit
  `Busy` from `ApplyWalBackpressure` propagates unchanged.
- Scripts (`TryExecuteScriptNonQuery`) refresh the read snapshot before compiling
  each statement and invalidate caches after each one, exactly like a standalone
  command, so a later statement sees another connection's DDL committed in
  between (`ScriptSnapshotRefreshTests`); they rethrow each statement's
  `ErrorCode`/`ExtendedErrorCode`.
- SQL `BEGIN`/`COMMIT`/`ROLLBACK` (`TryExecuteTclDirectNonQuery`) map the API's
  `InvalidOperationException` to SQLite's message with `ResultCode.Error` and
  keep it as `InnerException`.
- `SatsaviCommand.Transaction`, when set, is checked by `EnsureConnection`
  (`SatsaviApiGuard.ValidateCommandTransaction`): same connection, still active.
- `SatsaviDiagnosticKind.Recovery` is reported by `Open` (`ReportOpenRecovery`)
  when the pager rolled back a hot journal while opening; later recoveries are
  only counted (`SatsaviStorageMetrics.Recoveries`).
- Tests: `Infrastructure/CommandErrorReportingContractTests.cs`,
  `Durability/PagerCrashRecoveryTests.Reopen_AfterHotJournalRecovery_*`.

### Backup and restore

- `BackupDatabase`: rejects an active explicit transaction
  (`InvalidOperationException`), yields writer ownership, takes the lease,
  writes `BTree.BackupTo` into a hidden staging file next to the destination,
  then `File.Move(..., overwrite: true)`. Staging files are always deleted.
- `RestoreDatabase` (static): source must exist, destination must not exist
  (`IOException`); copies with progress to a staging file, flushes, checks the
  magic header (`ResultCode.NotADb`), opens it with `VerifyIntegrityOnOpen`,
  then publishes with a non-overwriting `File.Move`.

### Public vs internal

Exported types are pinned by
`tests/SatsaviDB.Tests/Infrastructure/PublicApiSurfaceTests.cs` (namespace
`SatsaviDB` or `SatsaviDB.IO` only, exact type list, SHA-256 member
fingerprint, and `docs/public-api-manifest.txt`). Everything else in this
folder is `internal`, including `TransactionContext`, `SatsaviApiGuard`,
`SatsaviErrorHandling`, the `internal set` accessors on many connection
properties (set by PRAGMA compilation).
