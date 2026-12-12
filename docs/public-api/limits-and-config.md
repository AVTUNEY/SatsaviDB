# Limits and global configuration

Part of the [public API contract](README.md).

## Compile-time limits

`SatsaviLimits` holds constants such as `MaxSqlLength` (1e9), `MaxColumn`
(2000), `MaxExprDepth` (1000), `MaxVariableNumber` (32766), `MaxAttached`
(10), `MaxLikePatternLength` (50000), page size 512 to 65536 (default 4096)
and `DefaultWalMaxFrames` (8192). The SQL ones are the defaults of the
per-connection limits below.

## Per-connection resource limits

`SatsaviResourceLimits` (per connection, `connection.ResourceLimits`):

- SQL ceilings: `MaxSqlLength`, `MaxColumn`, `MaxExprDepth`, `MaxParserDepth`,
  `MaxCompoundSelect`, `MaxFunctionArg`, `MaxAttached`, `MaxVariableNumber`.
  Each must be positive (`ArgumentOutOfRangeException` otherwise) and may be
  lowered for untrusted workloads and boundary testing. Changing a SQL limit
  clears the connection's plan cache.
- Memory ceilings: `QueryMemoryLimitBytes` and `ConnectionMemoryLimitBytes`
  (bytes; 0 means unlimited; negative throws `ArgumentOutOfRangeException`).
  Exceeding them throws `SatsaviException(NoMem)`.
- Limits are checked at allocation, parsing and compilation boundaries, so
  lower them before executing untrusted SQL. The object belongs to its
  connection and must not be mutated while a command is executing.

## GlobalConfig

`GlobalConfig.Instance` is a process-wide singleton; `Reset()` restores
defaults. It holds settings only, never data. Configure it before opening
connections; per-connection limits and cache settings are preferred when
isolation is required, and mutating it concurrently with initialization or
active operations is not supported.

| Property | Effect |
|---|---|
| `MemoryLimit` | Process-wide temporary-memory cap in bytes (0 = none) |
| `ExternalSortThreshold` | Estimated in-memory sort bytes before rows spill to temporary storage (default 4 MiB; 0 disables threshold-based spilling) |
| `ThreadSafe` | Read only by `Initialize()` (sets mutex mode and registers the built-in VFSs); nothing in the engine calls `Initialize()` |
| `TopKHeapMaxSize` | Not read by the engine today |

Settings that did nothing (`EnableResultCache`, `EnableQueryPlanCache`,
`WalAutoCheckpoint`, page-cache, lookaside, mmap, heap-alarm, index-seek,
`LogCallback`/`Log`) were removed (ADR-0010); use per-connection settings and
PRAGMAs.
