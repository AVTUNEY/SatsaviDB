# Soak and scale gates

## `tools/storage-soak.ps1`

Repeats a storage stress filter until a deadline.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-DurationMinutes` | `60` | Wall-clock budget (>= 1). A new iteration starts while now < deadline, so the last iteration can overrun |
| `-Configuration` | `Release` | Build configuration |
| `-NoBuild` | off | Skip the test build |

Filter (`FullyQualifiedName~` each):

| Test or class | File |
| --- | --- |
| `SeededProcesses_WritersReadersAndCheckpointsPreserveEveryCommit`, `SeededHardKillCampaign_AlwaysReopensWithIntegrity`, `HardKill_AfterAcknowledgedCommits` | `tests/SatsaviDB.Tests/Concurrency/MultiProcessSafetyTests.cs` |
| `SustainedWalStress_MultipleConnectionsPreserveAllCommits`, `SeededWriterSchedules_PreserveEveryAcknowledgedCommit`, `WalBackpressure*`, `CheckpointModes*` | `tests/SatsaviDB.Tests/Storage/ProductionStorageTests.cs` (`CheckpointModes` also matches `Infrastructure/ConnectionTransactionContractTests.cs`) |
| `FaultInjectingVfsTests`, `WalIoFaultTests`, `WalCrashRecoveryTests` | `tests/SatsaviDB.Tests/Durability/` |
| `WalIndexFileTests` | `tests/SatsaviDB.Tests/Storage/WalIndexFileTests.cs` |

- Pass: every iteration's `dotnet test` exits 0; prints
  `Storage soak passed <n> iterations over <m> minute(s).`
- Artifacts: console only. On WAL stress failure, `ProductionStorageTests`
  copies diagnostics to `SATSAVI_WAL_FAILURE_DIR` (default
  `%TEMP%/SatsaviDB_WalFailures`).
- CI: `storage-soak` job, scheduled or manual only, `-DurationMinutes 60 -NoBuild`,
  75-minute timeout. `release-candidate-gate.ps1 -SoakMinutes <n>` runs it when
  `n > 0` (default 0, skipped).
- `docs/production-hardening.md` asks for at least 60 minutes on scheduled CI.

## `tools/scale-qualification.ps1`

Runs the harness in `--scale` mode (`benchmarks/SatsaviDB.Benchmarks/Qualification/ScaleQualification.cs`)
and checks its JSON report.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Profile` | `million` | `smoke` (10,000 rows), `million` (1,000,000), `ten-million` (10,000,000) |
| `-Configuration` | `Release` | Build configuration |
| `-OutputDirectory` | `perf-results/scale` | Report and database folder |
| `-CachePages` | `8000` | Writer connection page cache (`--cache-pages`) |
| `-ReaderCachePages` | `500` | Concurrent reader cache (`--reader-cache-pages`) |
| `-ReadersOnly`, `-SortOnly`, `-ScanOnly`, `-OpenOnly` | off | Read-only modes against an existing database; mutually exclusive and need `-Database` |
| `-OpenOperations` | `100` | Cold-open count (`--open-operations`) |
| `-Database` | none | Existing database for read-only modes |
| `-KeepDatabase` | off | Keep the generated database (`--keep-database`) |
| `-NoBuild` | off | Skip building the benchmark project |

### What the full profile does

In `ScaleQualification.Run`: creates the schema; `bulk-load` of all rows in
batches (harness default 10,000); `ANALYZE`; exact count check; captures plans
for point, secondary range, sort, group, and join queries; point lookups (cold,
warm, misses), secondary ranges, several reader measurements, concurrent readers
and writers (8 each by default), a truncate checkpoint (fails if busy),
`PRAGMA integrity_check` (must be `ok`), and reopen.

### Outputs

| Mode | Report | Database |
| --- | --- | --- |
| full | `<OutputDirectory>/<profile>-results.json` | `<OutputDirectory>/<profile>-database/` |
| `-ReadersOnly` | `<profile>-reader-results.json` | `-Database` |
| `-SortOnly` | `<profile>-sort-results.json` | `-Database` |
| `-ScanOnly` | `<profile>-scan-results.json` | `-Database` |
| `-OpenOnly` | `<profile>-open-results.json` | `-Database` |

The report (`ScaleReport`) includes `Status`, `Error`, start and end times,
`Rows`, batch size, reader and writer counts, cache settings, ingest layout,
key order, database and WAL bytes, captured plans, and `Measurements`.

### Pass criteria

- Harness exits 0.
- Report `Status` is `passed`.
- Report `Rows` equals the profile row count.
- At least 14 measurements in full mode, 3 with `-ScanOnly`, 1 with the other
  read-only modes.

Prints `Scale qualification passed: profile=<p> rows=<n> report=<path>`.

### CI and runtime

CI: the `file-performance` job runs `-Profile smoke -NoBuild -OutputDirectory
artifacts/scale` on every push and pull request and uploads the JSON report as
artifact `scale-smoke`. The smoke profile took about 4 s locally (2026-12-12);
larger profiles scale with the row count, and the ten-million profile is
intended for a dedicated machine. Historical results and
commands are in
[../perf/scale-optimization/README.md](../perf/scale-optimization/README.md);
those evidence files under `perf-results/` are git-ignored.

### Harness flags not exposed by the script

`ScaleQualification` also accepts `--batch-size`, `--payload-bytes`,
`--point-operations`, `--concurrent-read-operations`,
`--concurrent-write-operations`, `--readers`, `--writers`, `--ingest-only`,
`--ingest-layout`, `--random-keys`, and `--external-sort-threshold-bytes`. Call
the harness directly to use them:

```bash
dotnet run --project benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj -c Release -- \
  --scale --rows 10000 --directory perf-results/scale/custom --output perf-results/scale/custom.json
```
