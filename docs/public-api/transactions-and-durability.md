# Transactions, durability and operations

Part of the [public API contract](README.md).

## Transactions and isolation

```csharp
using var tx = connection.BeginTransaction(TransactionIsolationLevel.Immediate);
// commands on `connection` run inside tx automatically
tx.Commit();
```

- Only one transaction per connection, owned by that connection. An
  unsupported `TransactionIsolationLevel` throws `ArgumentOutOfRangeException`.
  Commands run in the active transaction without setting
  `Command.Transaction`. If set, it must belong to the command's connection
  and be active, or execution throws `InvalidOperationException`.
- `Commit()` and `Rollback()` are synchronous. `IsActive` is `true` while the
  transaction can still be committed or rolled back.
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
  transaction in SQL on the owning connection marks the `SatsaviTransaction`
  object inactive.
- Deferred foreign-key violations make `Commit()` throw `SatsaviException`
  (`ExtendedResultCode.ConstraintForeignKey`) after an automatic rollback.

## Durability modes

`SatsaviConnection.DurabilityMode` (maps to `PRAGMA synchronous` 0 to 3):

| Mode | Meaning |
|---|---|
| `Off` | No sync calls |
| `Normal` | In WAL mode commits publish without an fsync each, which lowers latency; the newest commits can be lost on OS or power failure |
| `Full` (default) | Sync on commit. The production default; use it when acknowledged commits must survive qualified failures |
| `Extra` | `PRAGMA synchronous = 3`. Unverified: which extra syncs the pager adds beyond `Full` |

Related: `WalAutoCheckpoint` (soft limit, 1000 frames by default, set by
PRAGMA), `WalMaxFrames` (hard limit, default `SatsaviLimits.DefaultWalMaxFrames`
= 8192; writers wait for a truncate checkpoint above it),
`BackgroundWalCheckpoint`, `GroupCommitDelayMilliseconds` (-1 adaptive,
otherwise clamped 0 to 100) and `GroupCommitMaxBatchSize` (clamped 1 to 4096).

## Backup, restore, checkpoint, health

- `BackupDatabase(dest, progress?, ct)`: consistent copy staged next to
  `dest` and moved over it (replacing an existing backup) only on success.
  Not allowed inside a transaction. Cancellation is cooperative and never
  publishes the staging file. `SatsaviBackupProgress.FractionComplete` is
  `BytesCopied / TotalBytes`, or 1 when `TotalBytes` is 0.
- `RestoreDatabase(backup, dest, progress?, ct)` (static): never overwrites.
  `dest` must not exist. The copy is header-checked and integrity-checked
  before it is published. Cancellation removes unpublished staging files.
- `Checkpoint(mode, progress?, ct)`: `Busy = true` when readers block it. An
  unsupported mode throws `ArgumentOutOfRangeException`. Cancellation is
  checked before and after the synchronous storage call only; it does not
  interrupt a checkpoint already inside the VFS.
- `GetHealthSnapshot()`: `Status` is `ok`, `wal-backpressure`,
  `checkpoint-failures` or `checkpoint-delayed`.
- `GetStorageMetrics()`: a `SatsaviStorageMetrics` snapshot. I/O counters are
  populated only for the built-in VFS ([vfs.md](vfs.md)).
- `SatsaviFileFormat.Inspect(path)`: header fields (`SatsaviFileFormatInfo`)
  read directly from the file without opening the database. Throws
  `SatsaviException(NotADb)` for unknown files or schema formats.

## Diagnostics

`SatsaviConnection.DiagnosticListener` receives `SatsaviDiagnosticEvent`
(`Kind`, `Timestamp`, `Message`, `WalFrames`, `WalBytes`, and, when known,
`ErrorCode`, `ExtendedErrorCode`, `Operation`, `DatabasePath`). It runs
synchronously on the operation thread and its exceptions are swallowed.

| Kind | Raised when |
|---|---|
| `CheckpointStarted`, `CheckpointCompleted`, `CheckpointBusy` | Checkpoint lifecycle |
| `WalBackpressureStarted`, `WalBackpressureReleased`, `WalBackpressureTimeout` | A writer waits on the WAL hard limit |
| `OperationFailed` | A database operation failed |
| `ConnectionPoisoned` | The connection became unusable ([errors.md](errors.md#poisoned-connections)) |
| `CleanupFailed` | A best-effort cleanup failed and the failure was suppressed |
| `Recovery` | `Open()` rolled back interrupted transactions from a hot journal |
