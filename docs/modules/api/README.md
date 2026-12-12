# API layer

**Purpose.** The public ADO-style surface of the engine: connection, command,
data reader, parameters, transactions, configuration, error codes and
operational diagnostics. It owns connection lifecycle, the
one-operation-per-connection lease, cross-connection schema refresh, writer
admission, and backup/restore. The user-facing contract is summarised in
[`docs/public-api/`](../../public-api/README.md); this page is the maintainer view.

**Folder / namespace.** `src/SatsaviDB/Api/**`, namespace `SatsaviDB` (all
public types). `Api/Types/CoreTypes.cs` is the exception: it declares
internal namespace `SatsaviDB.Types` (storage helper types such as `LogEst`,
`BusyHandler`, `FuncDefHash`) used only by `Storage/BTree/*`.

**Depends on / used by.** Calls into the compiler
(`SqlCompilationPipeline`, `Parser`, `SqlStatementCompiler`), execution
(`SatsaviStatement`, `Vdbe`, `StatementPool`), storage (`BTree`, `Pager`,
`DatabaseEnvironment`, `Wal`) and infrastructure caches. Used by applications,
`src/SatsaviDB.Console`, `src/SatsaviDB.Desktop` (public API only), samples,
tests and benchmarks.

## Invariants

- A command never re-executes a program compiled against an older schema: `SatsaviCommand.Prepare`
  records `SatsaviConnection.PlanGeneration`; `EnsureCompiled` releases the compiled statement when it
  differs (`SchemaNameCollisionTests.ReexecutingSameCreate*`).
- One operation at a time per connection. `SatsaviConnection.EnterOperation`
  CASes a fresh nonzero lease id into `_activeOperation` and returns it, or
  throws `InvalidOperationException` ("Concurrent operations on one
  SatsaviConnection are not supported") when one is held. `ExitOperation(lease)`
  ends the per-query memory budget (`ExecutionMemoryBudget.EndQuery`) and clears
  the slot only if it still holds that id, so a late or repeated release can
  never end another operation's lease.
- Lease holders: `SatsaviCommand.ExecuteNonQuery` / `ExecuteScalar` (for the
  call), `SatsaviCommand.ExecuteReader` (until the reader finishes, errors, or
  is disposed, via `ReleaseReaderOperation`; the command keeps the lease id in
  `_readerLease`, and a first-step error in `SatsaviDataReader.Advance` releases
  it before `ExecuteReader` rethrows), `SatsaviConnection.BackupDatabase`
  and `SatsaviConnection.Checkpoint`. Not lease holders: `BeginTransaction`,
  `SatsaviTransaction.Commit/Rollback`, `GetStorageMetrics`,
  `GetHealthSnapshot`, `CreateCommand`.
- Internal schema/statistics reads set `SatsaviCommand.BypassOperationLease`
  (`SatsaviConnection.LoadSchema`, `LoadPersistedStatistics`,
  `PersistStatistics`, `ExecuteStatisticsNonQuery`) so they can run inside an
  already-leased operation. Bypassed commands also skip the writer gate.
- `EnsureOpen` (`SatsaviConnection.cs`) checks, in order: disposed
  (`ObjectDisposedException`), open (`InvalidOperationException`), poisoned
  (`SatsaviException` with `ResultCode.Abort` / `ExtendedResultCode.AbortRollback`).
- A connection is poisoned once, by `MarkConnectionPoisoned`
  (`SatsaviConnection.Transactions.cs`), when commit/rollback fails
  ambiguously. It stays unusable until disposed; `IsPoisoned` exposes it.
- At most one `SatsaviTransaction` per connection
  (`SatsaviApiGuard.ThrowIfTransactionAlreadyActive` in `BeginTransaction` and
  `BeginTransactionDirect`). SQL `BEGIN/COMMIT/ROLLBACK` and the API share the
  same state: `OnExplicitTransactionEnded` calls
  `SatsaviTransaction.CompleteExternally`.
- `:memory:` connections never refresh snapshots and never take the writer
  gate (`RefreshReadSnapshot`, `EnterWriterGate`, `RetainWriterGate` all
  short-circuit on `_openedDataSource == ":memory:"`). Each `:memory:` open gets
  a private `MemStore` (`MemoryVfs.Open` with a path not starting with `/`).
- Resource-limit setters validate eagerly; SQL-limit changes clear the
  connection plan cache through the callback passed in the
  `SatsaviConnection` constructor (`new SatsaviResourceLimits(ClearQueryPlanCache)`).

## Key types

| Type | File | Role |
|---|---|---|
| `SatsaviConnection` (partial) | `Api/Connection/SatsaviConnection*.cs` | Lifecycle, schema load, lease, caches, backup/restore, metrics |
| `TransactionContext` | `Api/Connection/TransactionContext.cs` | Internal per-transaction state machine and index undo log |
| `AttachedDatabase` | `Api/Connection/AttachedDatabase.cs`, `SatsaviConnection.AttachedTransactions.cs` | One attached file: storage connection, writer lease, observed schema cookie |
| `SatsaviCommand` | `Api/Commands/SatsaviCommand.cs` | Prepare/execute, parameter binding, writer-gate decisions, cache invalidation |
| `SatsaviDataReader` | `Api/Commands/SatsaviDataReader.cs` | Forward-only reader, per-row string/value caches, UTF-8 span access |
| `SatsaviParameter`, `SatsaviParameterCollection` | `Api/Commands/SatsaviParameter.cs` | Typed, non-boxing bindings |
| `SatsaviTransaction`, `TransactionIsolationLevel` | `Api/Transactions/SatsaviTransaction.cs` | API transaction handle and savepoints |
| `GlobalConfig` | `Api/Configuration/GlobalConfig.cs` | Process-wide singleton settings |
| `SatsaviResourceLimits`, `SatsaviLimits` | `Api/Configuration/` | Per-connection limits and compile-time constants |
| `OpenFlags`, `LockType` | `Api/Configuration/SatsaviConstants.cs` | VFS flags (public for VFS implementers) |
| `ResultCode`, `ExtendedResultCode` | `Api/Core/ResultCode.cs` | Error codes; `ExtendedResultCode.Primary` masks low byte |
| `SatsaviException` | `Api/Core/SatsaviException.cs` | Only engine exception type; also `SatsaviErrorHandling.IsCritical` |
| `SatsaviApiGuard` | `Api/Core/SatsaviApiGuard.cs` | Central argument/state checks with fixed messages |
| Operational records | `Api/Core/SatsaviOperationalTypes.cs`, `Api/Diagnostics/*` | Durability/checkpoint enums, health, diagnostics, metrics |
| `SatsaviFileFormat` | `Api/Core/SatsaviFileFormat.cs` | Header inspection without opening a connection |

## Flow

Request lifecycle, open/close, execution, transactions, schema and writer coordination: [flow.md](flow.md).
ATTACH, DETACH and multi-database transactions: [attached-databases.md](attached-databases.md).

## Process-wide state

| State | Location | Holds / key | Cleared by | Crosses DBs? |
|---|---|---|---|---|
| `_stringPool` | `SatsaviConnection.cs` | Interned identifier strings | never | yes (names only) |
| `VirtualFileSystemFactory` | `SatsaviConnection.cs` (public static) | User VFS resolver | caller | yes |
| `VfsRegistry._list` | `Storage/VirtualFileSystem/VfsRegistry.cs` | Last VFS opened, by `Name`; every `Open` re-registers as default | `Unregister` | yes; keeps the last connection's `CountingVfs` alive |
| `GlobalConfig._instance` | `GlobalConfig.cs` | Settings only (`ThreadSafe`, `MemoryLimit`, `ExternalSortThreshold`, `TopKHeapMaxSize`) | `Reset` | yes (settings, no data) |
| `StatementPool` (static + `[ThreadStatic]`) | `Infrastructure/Memory/StatementPool.cs` | Up to 32 statements plus one per thread | never | rebound to new `Vdbe` on rent |
| `TransactionContext.s_nextId` | `TransactionContext.cs` | Monotonic id | never | id only |
| `ExecutionMemoryBudget.s_globalBytes` | `Infrastructure/Memory/ExecutionMemoryBudget.cs` | Process temp-memory total vs `GlobalConfig.MemoryLimit` | `Release` | yes (accounting) |
| `DatabaseEnvironment.Environments` | `Storage/Core/DatabaseEnvironment.cs` | Writer queue, group commit, by full path | `Release` refcount | per path |
| `MemoryVfs._shared` | `Storage/VirtualFileSystem/MemoryVfs.cs` | Named stores for paths starting `/` | last handle close | by name |

## Tests

- Contracts: `tests/SatsaviDB.Tests/Infrastructure/*ContractTests.cs`,
  `PublicApiSurfaceTests.cs`, `PublicApiContractFixtureTests.cs` (builds
  `tests/SatsaviDB.PublicApiContract`), `ApiCodingStandardsTests.cs`.
- Behaviour: `tests/SatsaviDB.Tests/Sql/CommandLifecycleTests.cs`,
  `Sql/DataReaderTypeTests.cs`, `Sql/ResourceLimitTests.cs`,
  `Concurrency/*Transaction*Tests.cs`, `Concurrency/WriterAdmissionQueueTests.cs`,
  `Durability/TransactionErrorHandlingTests.cs`,
  `Storage/ProductionStorageTests.cs` (backup/restore, checkpoint, health),
  `Performance/ApiAllocationBaselineTests.cs`.

## How to change it

- **Add a public member.** Edit the type, then update the baseline in
  `PublicApiSurfaceTests` (type list and fingerprint) and regenerate
  `docs/public-api-manifest.txt` with
  `dotnet run --project tests/SatsaviDB.PublicApiContract -- --write-manifest docs/public-api-manifest.txt`.
  Do not add XML docs (ADR-0001); document the member's contract (units,
  ranges, defaults, exceptions, ownership, threading) in the matching page of
  `docs/public-api/`.
- **Add a guarded state check.** Add a `Throw*` helper to `SatsaviApiGuard`
  and assert the exception type/message in a `*ContractTests.cs` file.
- **Add a new statement kind that writes.** Give it traits in
  `StatementClassifier.ClassifyKeyword` and `ClassifyStatement`, or it will run
  without the up-front writer gate and without cache invalidation.
- **Add a diagnostic.** Add a `SatsaviDiagnosticKind` value (public API change)
  and emit it through `SatsaviConnection.ReportDiagnostic`.

## Known issues and risks

- **Lease gaps.** Transactions and `GetStorageMetrics` (which calls
  `_btree.RefreshReadSnapshot()`) do not take the lease. Unverified: effect on
  an open reader's snapshot.
- **Inert setting.** `GlobalConfig.TopKHeapMaxSize` is read only by the uncalled
  `ExternalSorter.GetOptimalHeapSize` (planner area, PLAN W1d.10).
- **`HasRows` is false after exhaustion** (`!_done || _hasRow`), unlike
  ADO.NET.
