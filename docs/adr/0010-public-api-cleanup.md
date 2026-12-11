# ADR-0010. Public API cleanup before 1.0.0-preview.1

Status: accepted
Date: 2026-12-12

## Context
A review of the public API layer (PLAN W1.5, W1.7–W1.12) found behaviour that
contradicts ADO.NET and SQLite conventions, and public members that do nothing.
The owner approved the public API changes needed to fix them while the package
is still pre-release. Each change below names the PLAN item and the tests that
pin it. The surface is pinned by `docs/public-api-manifest.txt` and
`PublicApiSurfaceTests`.

## Decision

### Commands are not pooled (W1.8)
`SatsaviConnection.CreateCommand` used to rent from a process-wide
`SatsaviCommandPool`, and `SatsaviCommand.Dispose` returned every command
(even ones created with `new`) to it. A disposed reference was handed to the
next caller, so a stale reference executed the new owner's SQL and a second
`Dispose` cleared the new owner's state. No token can tell two holders of the
same object apart, so the pool is removed: `CreateCommand` allocates, and a
disposed command stays disposed. Signatures are unchanged; the behaviour now
matches ADO.NET providers.

Cost: one command object (112 bytes) per `CreateCommand`. The allocation
baseline `command_rent_return = 0` measured the pool and is replaced by
`command_create_dispose = 112`. Prepared re-execution and reader paths are
unchanged (0 B/op). Tests: `CommandLifecycleTests.StaleCommandReference_*`,
`DisposingDirectlyConstructedCommand_*`.

### Command.Transaction is validated; Recovery is emitted (W1.12)
`SatsaviCommand.Transaction` was stored and never read. Requiring it on every
command inside a transaction (Microsoft.Data.Sqlite) would break the
documented contract that commands join the connection's transaction, so it
stays optional; when it is set it must belong to the command's connection and
still be active, otherwise execution throws `InvalidOperationException`, as
other ADO.NET providers do. `SatsaviDiagnosticKind.Recovery` is kept and now
reported when `Open` rolls back a hot journal. Error paths keep their codes:
script failures carry the statement's codes, SQL `BEGIN`/`COMMIT`/`ROLLBACK`
misuse is `ResultCode.Error` with the cause as `InnerException`, and a WAL
hard-limit timeout is no longer reported as a foreign writer. Tests:
`CommandErrorReportingContractTests`, `PagerCrashRecoveryTests`.

### Dead caches and inert settings removed (W1.5)
Removed after checking for references in `src/` (including Console and
Desktop), `tests/`, `benchmarks/`, `tools/` and `samples/`:
- Public: `SatsaviDB.IO.MemoryJournal` (never used by the engine);
  `GlobalConfig.EnableResultCache`, `EnableQueryPlanCache`, `WalAutoCheckpoint`,
  `PageCacheSize`, `PageCacheSlotSize`, `LookasideSize`, `LookasideSlots`,
  `DefaultMmapSize`, `MaxMmapSize`, `HeapAlarmThreshold`, `HeapAlarmCallback`,
  `AdaptiveMemoryThresholds`, `EnableIndexSeekBatching`, `IndexSeekBufferSize`,
  `LogCallback` and both `Log` overloads. None was read by the engine, so
  setting them had no effect; the engine never logged through `LogCallback`.
- Internal: `QueryResultCache`, `ResultSetCache`, `GlobalConfig.QueryPlanCache`
  and `StatisticsRegistry` (written or cleared, never read; process-wide and not
  keyed by database), and the unreferenced `StatementCache`, `MemValuePool`,
  `SatsaviParameterPool`, `UnmanagedPageCache`, `UnmanagedMemoryPool`,
  `HybridPageCache`, `TableAnalyzer`, `ComparerCache`, `ByteArrayPoolHelper`,
  `ColumnStatistics`. Tests that only exercised them were deleted; the
  read-after-write checks in `ResultCacheTests` were kept as
  `ReadAfterWriteTests`.
- Kept: `GlobalConfig.TopKHeapMaxSize` (read by `ExternalSorter`, whose fate is
  PLAN W1d.10), `ThreadSafe`/`Initialize`/`IsInitialized` (they change mutex
  mode when called), and the `SatsaviLimits` constants.

## Consequences
- Code that kept using a command after `Dispose` now gets
  `ObjectDisposedException` instead of silently sharing state.
- Applications that create a command per query allocate one more object per
  query; reuse a prepared command on hot paths.
- Callers that set a removed `GlobalConfig` property or used `MemoryJournal`
  no longer compile; none of them changed behaviour.
- A command whose `Transaction` was set to a committed or foreign transaction
  now fails instead of running outside it.
