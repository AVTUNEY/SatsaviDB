# SatsaviDB public API contract

This is the supported surface of the `SatsaviDB` package, version
`1.0.0-preview.1`. It is derived from the exported types in `src/SatsaviDB`
and the contract tests in `tests/SatsaviDB.Tests/Infrastructure/`. Maintainer
details live in [`docs/modules/api/README.md`](modules/api/README.md).

## How the contract is enforced

- `PublicApiSurfaceTests.ExportedTypesStayWithinSupportedNamespaces`: only
  namespaces `SatsaviDB` and `SatsaviDB.IO` may export types.
- `PublicApiSurfaceTests.ExportedTypeNamesMatchBaseline`: the exact type list
  below.
- `PublicApiSurfaceTests.PublicMemberSignaturesMatchBaseline`: a SHA-256
  fingerprint of every public constructor, method, property, field and event.
- `PublicApiSurfaceTests.HumanReadableManifestMatchesExportedSurface`: the
  signature list in `docs/public-api-manifest.txt` (regenerate with
  `dotnet run --project tests/SatsaviDB.PublicApiContract -- --write-manifest docs/public-api-manifest.txt`).
- `PublicApiContractFixtureTests.ExternalConsumer_CompilesAndRunsUsingOnlySupportedApi`
  builds `tests/SatsaviDB.PublicApiContract` against public members only.
- `ApiCodingStandardsTests`: no sync-over-async or fake `Task` APIs.

Any change to the surface must update those baselines deliberately.

## Types

**Namespace `SatsaviDB`**

| Type | Kind | Purpose |
|---|---|---|
| `SatsaviConnection` | sealed class, `IDisposable` | Database handle; owns storage, caches, transaction |
| `SatsaviCommand` | sealed class, `IDisposable` | SQL text, parameters, execution |
| `SatsaviDataReader` | sealed class, `IDisposable` | Forward-only result rows |
| `SatsaviParameter`, `SatsaviParameterCollection` | sealed classes | Bindings |
| `SatsaviTransaction` | sealed class, `IDisposable` | Explicit transaction and savepoints |
| `TransactionIsolationLevel` | enum | `Deferred`, `Immediate`, `Exclusive` |
| `SatsaviException` | sealed exception | All engine errors |
| `ResultCode`, `ExtendedResultCode` | enum, static class | Primary and extended error codes |
| `ColumnType` | enum | Storage class of a result value |
| `SatsaviDurabilityMode` | enum | `Off`, `Normal`, `Full`, `Extra` |
| `SatsaviCheckpointMode` | enum | `Passive`, `Full`, `Restart`, `Truncate` |
| `SatsaviCheckpointResult`, `SatsaviCheckpointProgress` | record structs | Checkpoint outcome and progress |
| `SatsaviBackupProgress` | record struct | `BytesCopied`, `TotalBytes` |
| `SatsaviStorageMetrics` | record struct | WAL, checkpoint, I/O, cache, writer-queue counters |
| `SatsaviDatabaseHealth` | record struct | Health summary (`Healthy`, `Status`, WAL limits, durability) |
| `SatsaviDiagnosticEvent`, `SatsaviDiagnosticKind` | record struct, enum | Diagnostic callback payload |
| `SatsaviFileFormat`, `SatsaviFileFormatInfo` | static class, record struct | Read header metadata from a file |
| `SatsaviResourceLimits` | sealed class | Per-connection SQL and memory limits |
| `SatsaviLimits` | static class | Compile-time limit constants |
| `GlobalConfig` | sealed class (singleton) | Process-wide settings |
| `OpenFlags`, `LockType` | enums | VFS open flags and lock levels |

**Namespace `SatsaviDB.IO`** (VFS extension point): `IVirtualFileSystem`,
`IVirtualFile`, `DefaultVfs`, `MemoryVfs`, `CountingVfs`, `CountingVfsMetrics`,
`CountingVfsSnapshot`, `VfsRegistry`, `FileControlOp`,
`AccessType`, `SyncFlags`, `ShmLockFlags`, `DeviceCharacteristics`.

## Connection

```csharp
using var connection = new SatsaviConnection("app.satsavi"); // no I/O yet
connection.BusyTimeout = 5000;                                // optional, before Open
connection.Open();
```

- Connection string: a path, `Data Source=<path>`, or `DataSource=<path>`
  (quotes allowed). `:memory:` opens a private in-memory database. An empty
  string opens `database.satsavi` in the working directory.
- The constructor does no I/O. `Open()` is idempotent; a disposed connection
  cannot be reopened (`ObjectDisposedException`).
- Configure before `Open()` if it must govern opening: `VerifyIntegrityOnOpen`,
  `ResourceLimits`, `PageCacheSizePages`, `DurabilityMode`, `BusyTimeout`.
- Convenience: `ExecuteNonQuery(sql)`, `ExecuteScalar(sql)`,
  `ExecuteQuery(sql)` (materialises `List<Dictionary<string, object?>>`).
- State: `IsOpen`, `IsPoisoned`, `LastInsertRowid`, `Changes`, `TotalChanges`,
  `InExplicitTransaction`. Many PRAGMA-backed properties (`QueryOnly`,
  `CaseSensitiveLike`, `LockingMode`, `Synchronous`, ...) are read-only
  publicly and change via `PRAGMA`.
- Operations: `BackupDatabase`, static `RestoreDatabase`, `Checkpoint`,
  `GetStorageMetrics`, `GetHealthSnapshot`.

## Threading model

- All instance members are synchronous and not thread-safe. Use one
  connection per concurrent operation (`SatsaviConnection` remarks).
- The engine enforces one active operation per connection: a second
  execute, backup or checkpoint while a command is running or a reader is
  open throws `InvalidOperationException` ("Concurrent operations on one
  SatsaviConnection are not supported"). Finish or dispose the reader first.
- File databases allow concurrent readers on separate connections and one
  writer at a time, across threads and processes. Writers wait up to
  `BusyTimeout` ms, then fail with `ResultCode.Busy`.
- `DiagnosticListener` runs synchronously on the operation thread; exceptions
  it throws are swallowed.
- `GlobalConfig` and `SatsaviConnection.VirtualFileSystemFactory` are process
  wide. Set them before opening connections; concurrent mutation is not
  supported.

## Disposal and ownership

- The caller owns and must dispose connections, commands, readers and
  transactions. Disposing the connection rolls back any active transaction and
  releases files, locks and caches.
- Disposing a reader releases the connection for the next operation. Reading
  to the end (`Read()` returns `false`) also releases it.
- Re-executing a command, or changing its `CommandText` or `Connection`,
  invalidates its previous reader. A command reuses one reader object.
- Every `CreateCommand()` returns a new object. After `Dispose()` (idempotent)
  every member that executes or reconfigures throws `ObjectDisposedException`.
- Disposing an active transaction rolls it back. Disposing a completed one
  does nothing. Rollback failures on dispose are reported as
  `SatsaviDiagnosticKind.CleanupFailed`, not thrown.

## Exceptions and error codes

| Situation | Exception |
|---|---|
| Null argument (connection string, SQL, parameter, name) | `ArgumentNullException` |
| Bad ordinal, unsupported enum value, non-positive limit, negative memory limit | `ArgumentOutOfRangeException` |
| Use after dispose | `ObjectDisposedException` (checked before "not open") |
| Connection not open, command without connection, nested/absent transaction, reader closed or no current row, concurrent operation | `InvalidOperationException` |
| `reader.GetOrdinal` unknown name | `IndexOutOfRangeException` |
| `Parameters[name]` unknown name | `KeyNotFoundException` |
| SQL, constraint, storage, limit and I/O failures | `SatsaviException` |

`SatsaviException` members: `SatsaviErrorCode` (int), `SatsaviExtendedErrorCode`,
`ResultCode` (primary code, derived from the extended code when present via
`ExtendedResultCode.Primary`), `Operation`, `DatabasePath`, `NativeErrorCode`
(VFS last error) and `IsTransient` (true for `Busy` and `Locked`).
`InnerException` is preserved (`ErrorHandlingContractTests`).

A connection becomes **poisoned** when a commit or rollback fails ambiguously.
Every later call throws `SatsaviException` with `ResultCode.Abort` /
`ExtendedResultCode.AbortRollback`. Dispose it and open a new connection.

SQL `BEGIN` in a transaction or `COMMIT`/`ROLLBACK` without one throw
`SatsaviException` (SQLite's message, `ResultCode.Error`, the API's
`InvalidOperationException` as `InnerException`). Scripts keep the failing
statement's codes. A WAL hard-limit timeout is `Busy` "WAL hard limit ...".

## Parameters

- Slots are numbered as in SQLite: `?` takes the next slot, `?NNN` slot NNN,
  each distinct `@name`/`:name`/`$name`/`#name` the next slot at first use; a
  repeated name reuses its slot. Names include the prefix and are
  case-sensitive (`@a`, `:a`, `@A` are three slots).
- A parameter binds to: its `SatsaviParameter(int index, ...)` slot; slot NNN
  for a `?NNN` name; the slot of its exact name; or, unprefixed, the `@`/`$`/`:`
  slot with that name (`InvalidOperationException` if several match, like
  Microsoft.Data.Sqlite). Insertion order does not matter.
- Other parameters fill the lowest unbound slots in insertion order; one with
  a name absent from the SQL only fills anonymous `?` slots. Unbound slots are
  NULL; bindings never carry over between executions.
- Typed setters avoid boxing: `SetInt64`, `SetInt32`, `SetDouble`, `SetText`,
  `SetBlob`, `SetNull`; `SetText(null)`/`SetBlob(null)` bind NULL.
- `Value`/`AddWithValue` conversions: `null`/`DBNull` to NULL; `bool`, `byte`,
  `short`, `int`, `long` to INTEGER; `float`, `double`, `decimal` to REAL
  (decimal via `double`); `string` to TEXT; `byte[]` to BLOB. At bind time
  `DateTime`/`DateTimeOffset` become ISO-8601 `"o"` text, `Guid` and anything
  else become `ToString()` text.
- Text and blob values are not copied; do not mutate them while the command
  runs. `ExecuteNonQuery` scripts reject parameters (`InvalidOperationException`).
- `Parameters.Clear()` never mutates parameters you hold. `Parameters[name]`
  is case-insensitive and returns the first match.

## Reading results

`ExecuteReader()` runs the statement up to the first row, so errors in the
first step surface from `ExecuteReader()`. Call `Read()` before accessing
values; access without a current row throws `InvalidOperationException`.

| Getter | Behaviour |
|---|---|
| `GetInt64`, `GetInt32` | Integer as is; real truncated; text parsed; otherwise `0`. `GetInt32` truncates the 64-bit value |
| `GetDouble`, `GetFloat` | Real; integer widened; text parsed; otherwise `0.0` |
| `GetBoolean` | `GetInt64(i) != 0` |
| `GetString` | `null` for NULL; numbers formatted invariantly; cached per row |
| `GetValue`, indexers | `null`, boxed `long`, `double`, `string` or `byte[]`; cached per row; allocates |
| `GetBlob` | New `byte[]` (allocates); `null` for NULL |
| `GetBlobLength`, `GetBytes(i, dest)`, `GetBytes(i, offset, dest)` | Copy into caller storage without allocating |
| `GetColumnType`, `GetDataTypeName`, `IsDBNull` | Storage class of the current value |
| `GetName`, `GetOrdinal`, `FieldCount` | Metadata. `GetName` returns the name with SQLite's spelling (as written for aliases and expressions, declared spelling for columns). `GetOrdinal` returns the first exact match, else the first case-insensitive match (like Microsoft.Data.Sqlite) |
| `Rows()`, `GetValues`, `GetSchemaTable` | Materialising helpers. `GetSchemaTable` is marked `RequiresUnreferencedCode`/`RequiresDynamicCode` (not for trimmed or NativeAOT apps) |

**Zero-copy UTF-8.** `GetUtf8Span(i)` returns a `ReadOnlySpan<byte>` over
the engine's row buffer. It is empty for NULL and is valid only until the next
`Read()`, reader disposal, or re-execution of the command. Copy it if it must
live longer. `GetUtf8ByteCount(i)` gives its length and
`GetUtf8Bytes(i, [offset,] dest)` copies it. For a non-text value the cell is
converted to text in place first (`VdbeMem.Stringify`). Unverified: whether
later typed getters on that cell still see the original type.

`HasRows` becomes `false` once the reader has been read to the end.

## Transactions and isolation

```csharp
using var tx = connection.BeginTransaction(TransactionIsolationLevel.Immediate);
// commands on `connection` run inside tx automatically
tx.Commit();
```

- Only one transaction per connection; commands run in it without setting
  `Command.Transaction`. If set, it must belong to the command's connection
  and be active, or execution throws `InvalidOperationException`.
- `Deferred` (default) takes the writer role at the first write.
  `Immediate` and `Exclusive` take it in `BeginTransaction` and hold it until
  commit or rollback. Unverified: any behavioural difference between
  `Immediate` and `Exclusive` beyond the write flag passed to the B-tree.
- Readers on other connections see committed snapshots. Inside a transaction
  the connection does not refresh its snapshot.
- `Save(name)`, `Rollback(name)`, `Release(name)` issue `SAVEPOINT`,
  `ROLLBACK TO SAVEPOINT` and `RELEASE` with the name quoted as an
  identifier. Blank names throw `ArgumentException`.
- SQL `BEGIN`/`COMMIT`/`ROLLBACK` and the API share state. Ending a
  transaction in SQL marks the `SatsaviTransaction` object inactive.
- Deferred foreign-key violations make `Commit()` throw `SatsaviException`
  (`ExtendedResultCode.ConstraintForeignKey`) after an automatic rollback.

## Durability modes

`SatsaviConnection.DurabilityMode` (maps to `PRAGMA synchronous` 0 to 3):

| Mode | Meaning |
|---|---|
| `Off` | No sync calls |
| `Normal` | In WAL mode commits publish without an fsync each; the newest commits can be lost on OS or power failure |
| `Full` (default) | Sync on commit. Use this when acknowledged commits must survive qualified failures |
| `Extra` | `PRAGMA synchronous = 3`. Unverified: which extra syncs the pager adds beyond `Full` |

Related: `WalAutoCheckpoint` (soft limit, 1000 frames by default, set by
PRAGMA), `WalMaxFrames` (hard limit, default `SatsaviLimits.DefaultWalMaxFrames`
= 8192; writers wait for a truncate checkpoint above it),
`BackgroundWalCheckpoint`, `GroupCommitDelayMilliseconds` (-1 adaptive,
otherwise clamped 0 to 100) and `GroupCommitMaxBatchSize` (clamped 1 to 4096).

## Backup, restore, checkpoint, health

- `BackupDatabase(dest, progress?, ct)`: consistent copy staged next to
  `dest` and moved over it on success. Not allowed inside a transaction.
- `RestoreDatabase(backup, dest, progress?, ct)` (static): never overwrites.
  `dest` must not exist. The copy is header-checked and integrity-checked
  before it is published.
- `Checkpoint(mode, progress?, ct)`: `Busy = true` when readers block it.
  Cancellation is checked before and after the storage call only.
- `GetHealthSnapshot()`: `Status` is `ok`, `wal-backpressure`,
  `checkpoint-failures` or `checkpoint-delayed`.
- `SatsaviFileFormat.Inspect(path)`: header fields without opening the
  database. Throws `SatsaviException(NotADb)` for unknown files or schema
  formats.

## VFS extension point (`SatsaviDB.IO`)

- Implement `IVirtualFileSystem` (open, delete, access, full path,
  randomness, sleep, time, last error) and `IVirtualFile` (read/write at
  offset, truncate, sync, size, lock/unlock, file control, shared memory,
  fetch). Return `ResultCode` values. `GetLastError()` feeds
  `SatsaviException.NativeErrorCode`.
- Plug it in with `SatsaviConnection.VirtualFileSystemFactory = path => vfs;`
  before `Open()`. The factory is also called with `":memory:"` for in-memory
  opens. When it returns `null`, the built-in `CountingVfs(new DefaultVfs())`
  is used. I/O counters in `GetStorageMetrics()` are only populated for the
  built-in VFS.
- `MemoryVfs.Instance` shares stores between opens of the same path when the
  path starts with `/`. The store is released after the last handle closes.
- `CountingVfs` wraps any VFS and counts calls/bytes into `CountingVfsMetrics`.
- `VfsRegistry` is a process-wide name registry. Opening a connection
  registers the VFS it used as the default.
- Contract tests: `VfsExtensionContractTests`.

## Limits

- `SatsaviLimits`: constants such as `MaxSqlLength` (1e9), `MaxColumn` (2000),
  `MaxExprDepth` (1000), `MaxVariableNumber` (32766), `MaxAttached` (10),
  `MaxLikePatternLength` (50000), page size 512 to 65536 (default 4096),
  `DefaultWalMaxFrames` (8192).
- `SatsaviResourceLimits` (per connection, `connection.ResourceLimits`):
  `MaxSqlLength`, `MaxColumn`, `MaxExprDepth`, `MaxParserDepth`,
  `MaxCompoundSelect`, `MaxFunctionArg`, `MaxAttached`, `MaxVariableNumber`
  (must be at least 1), and `QueryMemoryLimitBytes` /
  `ConnectionMemoryLimitBytes` (0 means unlimited; exceeding them throws
  `SatsaviException(NoMem)`). Changing a SQL limit clears the connection's
  plan cache.

## GlobalConfig

`GlobalConfig.Instance` is a process-wide singleton; `Reset()` restores
defaults. It holds settings only, never data:

| Property | Effect |
|---|---|
| `MemoryLimit` | Process-wide temporary-memory cap (0 = none) |
| `ExternalSortThreshold` | Sort bytes before spilling to temp storage (default 4 MiB; 0 disables) |
| `ThreadSafe` | Read only by `Initialize()` (sets mutex mode); nothing in the engine calls `Initialize()` |
| `TopKHeapMaxSize` | Not read by the engine today |

Settings that did nothing (`EnableResultCache`, `EnableQueryPlanCache`,
`WalAutoCheckpoint`, page-cache, lookaside, mmap, heap-alarm, index-seek,
`LogCallback`/`Log`) were removed (ADR-0010); use per-connection settings and
PRAGMAs.
