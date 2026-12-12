# Testing

How the SatsaviDB test projects are laid out, how to run them, and how to add
each kind of test. Release gates that wrap these tests are in
[qualification/README.md](qualification/README.md).

## Test projects

| Project | Kind | Purpose |
| --- | --- | --- |
| `tests/SatsaviDB.Tests` | xUnit 2.9 test assembly, `net10.0` | All unit, SQL, differential, durability, concurrency, contract, and allocation tests |
| `tests/SatsaviDB.PublicApiContract` | Console exe | External-consumer smoke using only public API; also writes the public API manifest |
| `tests/SatsaviDB.PackageConsumer` | Console exe, not in `SatsaviDB.slnx` | Consumes the packed `.nupkg` only; driven by `tools/package-smoke.ps1` |

`tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj` references:

- `src/SatsaviDB` (the engine; `src/SatsaviDB/Properties/AssemblyInfo.cs` grants
  `InternalsVisibleTo("SatsaviDB.Tests")`, so tests can use internal types).
- `tools/SatsaviDB.MultiProcessProbe`, `tests/SatsaviDB.PublicApiContract` and
  `src/SatsaviDB.Console` with `ReferenceOutputAssembly="false"`. This only
  forces them to build; tests launch their DLLs as child processes.
- `Microsoft.Data.Sqlite` and `SQLitePCLRaw.bundle_e_sqlite3` as the reference
  engine for differential tests.
- `Fixtures/**/*.satsavi` and `Fixtures/**/*.json`, copied to the output directory.

## Directory layout

From `tests/SatsaviDB.Tests/README.md`. Folders do not define namespaces; every
test is in the `SatsaviDB.Tests` namespace, so filters by class name keep working.

| Directory | Owns |
| --- | --- |
| `Sql` | SQL surface: functions, constraints, joins, subqueries, pragmas, FTS, JSON, window, virtual tables, SQLite differential tests |
| `Compiler` | Tokenizer, parser, binder, logical and physical planning, code generation |
| `Execution` | VDBE, registers, pools, sorting, result and plan caches |
| `Storage` | B-tree, pager and page cache, indexes, records, WAL structures, production storage stress |
| `Concurrency` | Writer admission, transactions, isolation, group commit, multi-process safety |
| `Durability` | Crash recovery, I/O faults, journals, corruption, file-format compatibility |
| `Performance` | Allocation and performance regression gates |
| `Infrastructure` | Helpers, assembly configuration, public API and contract tests |
| `Fixtures` | Released database files with `manifest.json` (see "Known gaps") |

Place a test in the directory that owns the behavior. Durability and performance
tests always stay in their dedicated directories so release gates are auditable.

## Running tests

```bash
# Whole suite (the release gate uses Release)
dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release

# One class, one method, or several (| means OR)
dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release \
  --filter "FullyQualifiedName~SqliteSemanticDifferentialTests"
dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release --no-build \
  --filter "FullyQualifiedName~WalIoFaultTests|FullyQualifiedName~WalCrashRecoveryTests"
```

- Only one trait exists: `[Trait("Category", "Utf8BufferPoolOptimization")]` in
  `Execution/Utf8BufferPoolTests.cs`. Use `FullyQualifiedName~` filters for
  everything else.
- The gate scripts use `--no-build` after a separate `dotnet build`, and the
  durability CI job adds `--blame-hang --blame-hang-timeout 2m`.
- Results written by `--logger trx` land in `TestResults/`, which is git-ignored.

## Parallelization

- `tests/SatsaviDB.Tests/Infrastructure/AssemblyInfo.cs` sets
  `[assembly: CollectionBehavior(DisableTestParallelization = true)]`. All test
  classes run one at a time; there is no `xunit.runner.json`.
- `Durability/WalIoFaultTests.cs` also defines the collection
  `"VFS fault serialization"` (`DisableParallelization = true`). It is used by
  `WalIoFaultTests`, `FaultInjectingVfsTests`, `TransactionErrorHandlingTests`,
  `WalCrashRecoveryTests`, and `VfsExtensionContractTests`. Add new tests that
  register or arm a fault VFS to this collection so they stay serialized if
  assembly-level parallelization is ever turned back on.
- Process-global state that justifies serialization: `PagerCrashInjection`
  (static `Configure`/`Clear` in `src/SatsaviDB/Storage/Pager/PagerCrashInjection.cs`),
  `GlobalConfig.Instance` (mutated and `Reset()` by
  `Storage/CompositeIndexAndBatchSeekTests.cs`), and
  `GC.GetAllocatedBytesForCurrentThread` measurements.

## Helpers

`tests/SatsaviDB.Tests/Infrastructure/DbHelper.cs` (`internal static class DbHelper`):

| Member | Use |
| --- | --- |
| `OpenTemporaryFile()` | Opens `test.satsavi` in a fresh `%TEMP%/SatsaviDB_Test_<guid>` directory with `DeleteFilesOnDispose = true`. Default choice for file-backed tests |
| `OpenFile(path)` | Opens a connection at a given path, creating the directory |
| `OpenFileInTempDirectory()` | Returns `(conn, tempDir)`; caller disposes and calls `DeleteDirectoryRecursive(tempDir)` |
| `DeleteDirectoryRecursive(path, retries)` | Retries on `IOException` (Windows file locks), then swallows |
| `Exec`, `Scalar`, `Query`, `Column` | Run SQL; `Query` returns `List<string[]>` with `"null"`, invariant numbers, `G15` doubles with `.0`, `(blob)` |
| `ScalarTimeout`, `ColumnTimeout` | Same with a 3 s default timeout; throw `TimeoutException` to catch hangs |

There are no shared xUnit class fixtures; the unused `FileDbFixture` and
`AsyncFileDbFixture` were removed. Add one only together with the tests that
inject it.

## Test isolation rules

- Every on-disk database goes in a new `Path.GetTempPath()` directory named with
  a GUID; never write into the repo or a fixed path. Clean up in `finally` or
  `Dispose` with `DbHelper.DeleteDirectoryRecursive`.
- Prefer `":memory:"` or `MemoryVfs` when the behavior is not storage-specific.
- Anything that arms global hooks must undo them in `finally`, for example
  `PagerCrashInjection.Clear()` and `GlobalConfig.Instance.Reset()`.
- Do not assume test order, and do not rely on state left by another class.
- Seeded randomized tests must take seeds from environment variables with a
  fixed fallback and print the seed and SQL in assertion messages.
- Tests that locate repo files walk up five directories from
  `AppContext.BaseDirectory` (`bin/<Configuration>/net10.0`). Keep that depth if
  you add such a test, and run from a normal build output path.

## Test categories and how to write them

### SQL behavior

Plain `[Fact]`/`[Theory]` tests in `Sql/` using `DbHelper.OpenTemporaryFile()`
or an in-memory connection plus `DbHelper.Query`. Assert on the string rows.

### SQLite differential

`Sql/SqliteDifferentialTests.cs` opens SatsaviDB with `DbHelper.OpenTemporaryFile()`
and SQLite with `Data Source=:memory:` (after `SQLitePCL.Batteries_V2.Init()`),
seeds both with `SeedBoth`, and compares rows with `AssertSameRows`. It has
fixed `[InlineData]` queries and the seeded `GeneratedMutationAndQueryCampaign_MatchesSqlite`.
To add a case, add an `[InlineData]` with an explicit `ORDER BY` (results are
compared in order), or extend the generator.

| Variable | Effect |
| --- | --- |
| `SATSAVI_DIFFERENTIAL_SEED`, `SATSAVI_DIFFERENTIAL_ITERATIONS` | Seed and length of the generated campaign; setting iterations also sets `DurabilityMode = Off` |
| `SATSAVI_SEMANTIC_SEED`, `SATSAVI_SEMANTIC_ITERATIONS` | Same for the semantic suite |
| `SATSAVI_TRANSACTION_SEED`, `SATSAVI_TRANSACTION_STEPS` | `Concurrency/TransactionModelHardeningTests.RandomizedTransactions_MatchReferenceModel` (defaults `0x71A5A`, 1500) |

### Random query comparison

`tools/query-comparison/` (Python, `sqlite3`) compares random work with SQLite; each script explains itself. Run them
after planner, executor or storage changes and keep every reduced case in a `Random*RegressionTests` file.
- `compare.py FIRST LAST`: queries, 120 per seed; `ROWS=240 QUERIES=40` for large tables; `shrink.py SEED NUMBER`.
- `compare_writes.py FIRST LAST`: writes, triggers, foreign keys, transactions, reopened files; compares every table after
  every statement; `STATEMENTS=500` for long runs; `shrink_writes.py SEED`.
- `compare_fts.py FIRST LAST`: full-text search.

### Semantic differential

`Sql/SqliteSemanticDifferentialTests.cs` targets NULL, DISTINCT, aggregate, and
join semantics (`sem_values` corpus), including the seeded
`GeneratedNullAggregateAndJoinQueries_MatchSqlite`. Add defect-class queries
here when a semantic bug is fixed. `Durability/SemanticDurabilityDifferentialTests.cs`
replays a corpus against SQLite across reopen, truncate checkpoint, and
crash points (`PagerCrashPoint` per journal mode).

### Crash injection

`Durability/PagerCrashInjectionTests.cs` pattern: open with
`DbHelper.OpenFileInTempDirectory()`, call `PagerCrashInjection.Configure(point => point == crashPoint)`,
assert `PagerCrashInjectionException`, then in `finally` call
`PagerCrashInjection.Clear()`. Recovery assertions live in
`PagerCrashRecoveryTests`, `WalCrashRecoveryTests`, `StorageRecoveryTests`,
`RollbackJournalDurabilityTests`, `JournalPlaybackDurabilityTests` and
`MultiDatabaseCommitRecoveryTests` (two-file commits through ATTACH) and
`IndexKeyOrderUpgradeCrashTests` (format-7 index rebuild, crash at the Nth hit of a point),
`RTreeCrashRecoveryTests` (R-tree rows and catalog rows, crash points and failed commits).

### Fault-injecting VFS

`Durability/FaultInjectingVfsTests.cs` wraps `DefaultVfs` in
`FaultInjectingVfs` (`src/SatsaviDB/Storage/VirtualFileSystem/FaultInjectingVfs.cs`)
with a seed, journal mode, and durability mode, calls
`Arm(new FaultIoRule(operation, ResultCode: ...))`, and checks `FaultInjected`
and the `Events` log. `WalIoFaultTests` uses a hand-written decorator
(`WalFailureVfs`) for disk-full, sync, and permission failures. Mark these classes
`[Collection("VFS fault serialization")]`.

### Multi-process

`Concurrency/MultiProcessSafetyTests.cs` launches
`tools/SatsaviDB.MultiProcessProbe/bin/<Configuration>/net10.0/SatsaviDB.MultiProcessProbe.dll`
with `dotnet` (`ProbePath()`); the configuration is taken from the test's own
output folder. The probe takes `<mode> <dbPath> [args]`; modes include `open`,
`hold`, `hold-write`, `wal-insert`, `wal-checkpoint-preserve-reader`,
`wal-write-loop`, `wal-insert-range`, `wal-read-checkpoint-loop`,
`durability-ack-loop`, `powercut-workload`, and `powercut-verify`. The test
and probe coordinate through ready and stop files in the temp directory. Add a
probe mode in `tools/SatsaviDB.MultiProcessProbe/Program.cs` when a new
cross-process scenario is needed. Optional:
`SATSAVI_WAL_FAILURE_DIR` sets where `Storage/ProductionStorageTests` copies WAL
diagnostics on failure; `SATSAVI_WAL_STRESS_SEED` seeds its WAL stress.

### Allocation baselines

`Performance/ApiAllocationBaselineTests.PublicApi_AllocationBaselinesRemainBounded`
measures bytes per operation with `GC.GetAllocatedBytesForCurrentThread()` (warm
up, five samples, median) against a `limits` dictionary (for example
`command_create_dispose = 112`, the size of one command; see ADR-0010).
`ConfirmedPerformanceRegressionTests` and `ConcatAllocationTests` use the same
before/after pattern. Measure on the current thread only, warm up first, and
change a limit only with a reviewed justification. Keep assertions out of the
measured loop (accumulate results, assert afterwards): xUnit 2.9's
`Assert.Equal(int, int)` allocates 448 B per call, which once consumed most of
`RepeatedUnpreparedSelfJoin_ReusesCursorLookupCaches`'s 1,024 B budget
(engine 560 B + assert 448 B). The engine's own figure also moves for a while
after warm-up: Dynamic PGO's instrumented code allocates about 48 B more per
execution until tier-1 code is installed, and under a loaded parallel run that
window can cover the whole measurement.

### Contract tests

`Infrastructure/*ContractTests.cs` pin public behavior: command parameters,
connection and transaction lifecycle, data reader, error handling, VFS
extension, and API lifecycle. `CliShellContractTests` runs the built
`src/SatsaviDB.Console/bin/<Configuration>/net10.0/satsavi.dll` with
`dotnet`, always with redirected stdin, and asserts stdout, stderr and the
exit code (see `docs/modules/console.md`). `ApiCodingStandardsTests` scans `src/SatsaviDB`
for sync-over-async patterns and checks `src/SatsaviDB/SatsaviDB.csproj` does
not override central correctness policy.

### Public API fingerprint and manifest

`Infrastructure/PublicApiSurfaceTests.cs` has four guards:

| Test | Baseline |
| --- | --- |
| `ExportedTypesStayWithinSupportedNamespaces` | Only `SatsaviDB` and `SatsaviDB.IO` |
| `ExportedTypeNamesMatchBaseline` | Hard-coded sorted type list |
| `PublicMemberSignaturesMatchBaseline` | Hard-coded SHA-256 `expectedFingerprint` |
| `HumanReadableManifestMatchesExportedSurface` | `docs/public-api-manifest.txt` and its `# SHA256:` line |

After a deliberate API change, regenerate the manifest (the path argument is
required; without it the program runs the smoke test instead and exits 0):

```bash
dotnet run --project tests/SatsaviDB.PublicApiContract -- --write-manifest docs/public-api-manifest.txt
```

Then update `expectedFingerprint` and the type list from the failure messages.
`Infrastructure/PublicApiContractFixtureTests` runs the built
`tests/SatsaviDB.PublicApiContract/bin/<Configuration>/net10.0/SatsaviDB.PublicApiContract.dll`
and requires exit code 0 within 30 s.

### File-format compatibility

`Durability/FileFormatCompatibilityTests.EveryReleasedFixture_OpensReadsAndPassesIntegrityCheck`
reads every `Fixtures/**/manifest.json`, checks the SHA-256 of the named file,
`SatsaviFileFormat.Inspect`, the row in `fixture_rows`, `PRAGMA integrity_check`,
and backup/restore. Generate a new fixture with
`dotnet run --project tools/SatsaviDB.FixtureGenerator -- <dest>.satsavi`.

## Notes on individual tests

Reasons behind test set-up that the code alone does not show:

- `SqliteSemanticDifferentialTests`: every mismatch found stays as a permanent
  regression. `GeneratedNullAggregateAndJoinQueries_MatchSqlite` runs the
  expensive nullable window-partition query (choice 6) exactly when
  `iteration % 1000 == 0`, so it stays deterministic and runs 1,000 times in
  the million-iteration release gate without making that gate impractical.
- `SqliteDifferentialTests.GeneratedMutationAndQueryCampaign_MatchesSqlite`:
  generated upserts use ids 10,000 to 10,255, so the table stays bounded and
  long campaigns explore operations instead of scanning an ever-growing table.
- `TransactionModelHardeningTests.RandomizedTransactions_MatchReferenceModel`
  sets `DurabilityMode.Off`: durability is qualified by the crash and fault
  suites, this campaign qualifies transaction state and cross-connection
  visibility, and an fsync per modelled step would only slow it down.
- `WalIoFaultTests` (`FailureMode.DeleteBeforeSync`): deleting the open WAL can
  fail on Windows (`IOException`) or with a permission error; both are
  swallowed and the sync still returns `IoErr`, which exercises the same failed
  durability boundary.
- `PageCacheLifecycleTests.RepeatedCapacityEviction_HasBoundedAllocations`
  evicts 10,000 pages before measuring so first-use `Dictionary.Remove` and
  tiered JIT/OSR setup stay outside the measured window on non-Windows runtimes.
- `CoreGapProbeTests.JoinOrderPlanner_ReordersNonUniqueIndexedFanout`:
  `bench_like` must keep more than 3,200 rows; with fewer, a generic 1%
  equality estimate would make the 32-row lookup table appear cheaper than the
  primary-key filter.
- `ProductionStorageTests.SelectiveWriterRebase_AlternatingWritersPreserveRowsAndSecondaryIndex`:
  the first count warms the first connection's table and index pages before
  the second writer changes both; the count after switching back checks that
  only changed cached pages are invalidated while connection-local logical
  index state is rebuilt.
- `tests/SatsaviDB.PackageConsumer/Program.cs` ignores a failed temp-directory
  cleanup so it cannot hide the package compatibility result.

## Known gaps

- None recorded. The restored `Fixtures/v1.0/basic.satsavi` and the committed
  `docs/public-api-manifest.txt` make `FileFormatCompatibilityTests` and
  `PublicApiSurfaceTests` pass on a clean checkout (verified 2026-12-12).
- `tests/SatsaviDB.Tests` builds without warnings. Keep it that way: use
  `async Task` tests with `await` instead of `Task.Wait`/`WaitAll` (xUnit1031),
  and annotate nullable reader values explicitly.
