# SatsaviDB public API contract

This is the supported surface of the `SatsaviDB` package, version
`1.0.0-preview.1`. It is derived from the exported types in `src/SatsaviDB`
and the contract tests in `tests/SatsaviDB.Tests/Infrastructure/`. The source
carries no XML documentation (ADR-0001), so these pages are the API reference
and the package ships without an IntelliSense XML file. Maintainer details
live in [`docs/modules/api/README.md`](../modules/api/README.md).

## Pages

| Page | Covers |
|---|---|
| [connection.md](connection.md) | Connection string, open, configuration properties, threading model, disposal and ownership |
| [commands-and-results.md](commands-and-results.md) | Commands, parameters, data readers |
| [transactions-and-durability.md](transactions-and-durability.md) | Transactions and savepoints, durability modes, backup, restore, checkpoint, health, diagnostics |
| [errors.md](errors.md) | Exceptions, result codes, poisoned connections |
| [limits-and-config.md](limits-and-config.md) | `SatsaviLimits`, `SatsaviResourceLimits`, `GlobalConfig` |
| [vfs.md](vfs.md) | `SatsaviDB.IO` VFS extension point and the contract an implementation must meet |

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
| `SatsaviBackupProgress` | record struct | `BytesCopied`, `TotalBytes`, `FractionComplete` |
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

Member names state their meaning; counters in `SatsaviStorageMetrics` and
`CountingVfsSnapshot` carry their unit in the name (`...Milliseconds`,
`...Microseconds`, `...Bytes`, otherwise a count).
