# Connection, threading and ownership

Part of the [public API contract](README.md).

## Connection

```csharp
using var connection = new SatsaviConnection("app.satsavi"); // no I/O yet
connection.BusyTimeout = 5000;                                // optional, before Open
connection.Open();
```

- Connection string: a path, `Data Source=<path>`, or `DataSource=<path>`
  (quotes allowed). `:memory:` opens a private in-memory database. An empty
  string opens `database.satsavi` in the working directory. A `null`
  connection string throws `ArgumentNullException`.
- The constructor does no I/O. `Open()` is synchronous and idempotent; a
  disposed connection cannot be reopened (`ObjectDisposedException`).
- Configure before `Open()` if it must govern opening: `VerifyIntegrityOnOpen`,
  `ResourceLimits`, `PageCacheSizePages`, `DurabilityMode`, `BusyTimeout`.
- Convenience: `ExecuteNonQuery(sql)`, `ExecuteScalar(sql)`,
  `ExecuteQuery(sql)` (materialises `List<Dictionary<string, object?>>`).
- State: `IsOpen`, `IsPoisoned`, `LastInsertRowid`, `Changes`, `TotalChanges`,
  `InExplicitTransaction`. Many PRAGMA-backed properties (`QueryOnly`,
  `CaseSensitiveLike`, `LockingMode`, `Synchronous`, ...) are read-only
  publicly and change via `PRAGMA`.
- Operations: `BackupDatabase`, static `RestoreDatabase`, `Checkpoint`,
  `GetStorageMetrics`, `GetHealthSnapshot` (see
  [transactions-and-durability.md](transactions-and-durability.md)).

### Configuration properties

| Property | Unit and range | Notes |
|---|---|---|
| `BusyTimeout` | Milliseconds | Maximum lock wait. Negative values are stored as 0. Applies to an open connection immediately |
| `PageCacheSizePages` | Pages, at least 1 (`ArgumentOutOfRangeException` otherwise) | Maximum pages kept in this connection's page cache. Settable before or after `Open()`; lowering it releases eligible cached pages |
| `ResourceLimits` | See [limits-and-config.md](limits-and-config.md) | The connection's own mutable limits object |
| `DurabilityMode` | `SatsaviDurabilityMode` | Unsupported values throw `ArgumentOutOfRangeException`. See [durability modes](transactions-and-durability.md#durability-modes) |
| `BackgroundWalCheckpoint` | bool | Changes affect later automatic checkpoint decisions only |
| `DiagnosticListener` | `Action<SatsaviDiagnosticEvent>?` | See [diagnostics](transactions-and-durability.md#diagnostics) |
| `VirtualFileSystemFactory` (static) | `Func<string, IVirtualFileSystem>?` | Process-wide; see [vfs.md](vfs.md). Set before opening connections that need it |

## Threading model

- All instance members are synchronous and not thread-safe. Use one
  connection per concurrent operation; create separate connections for
  concurrent readers.
- The engine enforces one active operation per connection: a second
  execute, backup or checkpoint while a command is running or a reader is
  open throws `InvalidOperationException` ("Concurrent operations on one
  SatsaviConnection are not supported"). Finish or dispose the reader first.
- A command and any reader it produced must not be used concurrently.
  `SatsaviParameterCollection` is not thread-safe and must not be modified
  while its command executes.
- File databases allow concurrent readers on separate connections and one
  writer at a time, across threads and processes. Writers wait up to
  `BusyTimeout` ms, then fail with `ResultCode.Busy`.
- `DiagnosticListener` runs synchronously on the operation thread; exceptions
  it throws are swallowed and never change database behaviour.
- `GlobalConfig` and `SatsaviConnection.VirtualFileSystemFactory` are process
  wide. Set them before opening connections; concurrent mutation is not
  supported.

## Disposal and ownership

- The caller owns and must dispose connections, commands, readers and
  transactions. A connection owns its pager, caches, transaction state and
  operation memory budget; disposing it rolls back any active transaction and
  releases file handles, locks, cached pages and pooled resources.
- Disposing a reader releases the connection for the next operation. Reading
  to the end (`Read()` returns `false`) also releases it.
- Re-executing a command, or changing its `CommandText` or `Connection`,
  invalidates its previous reader. Assigning a different `Connection` also
  releases the prepared statement, so the next execution compiles against the
  new database. A command reuses one reader object.
- Disposing a command returns its internal statements and buffers to the
  owning connection.
- Every `CreateCommand()` returns a new object. After `Dispose()` (idempotent)
  every member that executes or reconfigures throws `ObjectDisposedException`.
- Disposing an active transaction rolls it back. Disposing a completed one
  does nothing. Rollback failures on dispose are reported as
  `SatsaviDiagnosticKind.CleanupFailed`, not thrown.
- Parameters are caller-owned objects. They stay valid after removal from, or
  clearing of, their collection.
