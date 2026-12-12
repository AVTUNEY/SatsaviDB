# Exceptions and error codes

Part of the [public API contract](README.md).

## Exceptions

| Situation | Exception |
|---|---|
| Null argument (connection string, SQL, parameter, name; `CountingVfs` inner VFS or metrics) | `ArgumentNullException` |
| Bad ordinal, unsupported enum value (isolation level, durability mode, checkpoint mode), non-positive limit or page-cache size, negative memory limit | `ArgumentOutOfRangeException` |
| Blank savepoint name | `ArgumentException` |
| Use after dispose | `ObjectDisposedException` (checked before "not open") |
| Connection not open, command without connection, nested/absent transaction, reader closed or no current row, concurrent operation | `InvalidOperationException` |
| `reader.GetOrdinal` unknown name | `IndexOutOfRangeException` |
| `Parameters[name]` unknown name | `KeyNotFoundException` |
| SQL, constraint, storage, limit and I/O failures | `SatsaviException` |

## `SatsaviException`

| Member | Meaning |
|---|---|
| `SatsaviErrorCode` | Primary code as `int` |
| `SatsaviExtendedErrorCode` | Extended code, 0 when none |
| `ResultCode` | Primary code, derived from the extended code when present via `ExtendedResultCode.Primary` |
| `Operation` | Database operation that failed, when known |
| `DatabasePath` | Database path involved, when known |
| `NativeErrorCode` | Implementation-specific VFS error (`IVirtualFileSystem.GetLastError`), when known |
| `IsTransient` | `true` for `Busy` and `Locked`: retrying after other connections release locks may succeed |

`InnerException` is preserved (`ErrorHandlingContractTests`).
`FromResultCode(rc, context?)` builds an exception whose message is
`"<context>: <rc>"` or `rc.ToString()`.

## Result codes

`ResultCode` uses SQLite's primary result code numbers (`OK` = 0 through
`Warning` = 28, `Row` = 100, `Done` = 101). `ExtendedResultCode` constants
are SQLite's extended codes: the primary code in the low byte and a
sub-code from bit 8 up (for example `ConstraintPrimaryKey =
Constraint | (6 << 8)`). `ExtendedResultCode.Primary(code)` masks the low
byte. The same numbers are returned by every VFS member ([vfs.md](vfs.md)).

## Poisoned connections

A connection becomes **poisoned** when a commit or rollback fails ambiguously,
so the storage state is unknown to it. `IsPoisoned` then returns `true` and
every later call throws `SatsaviException` with `ResultCode.Abort` /
`ExtendedResultCode.AbortRollback`. Dispose it and open a new connection.
A `ConnectionPoisoned` diagnostic is raised when it happens.

## SQL transaction statements

SQL `BEGIN` in a transaction or `COMMIT`/`ROLLBACK` without one throw
`SatsaviException` (SQLite's message, `ResultCode.Error`, the API's
`InvalidOperationException` as `InnerException`). Scripts keep the failing
statement's codes. A WAL hard-limit timeout is `Busy` "WAL hard limit ...".
