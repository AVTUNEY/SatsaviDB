# Benchmarks module

`benchmarks/SatsaviDB.Benchmarks` is the only benchmark project (console exe,
`net10.0`, `Optimize=true`). It references `src/SatsaviDB` (with
`InternalsVisibleTo("SatsaviDB.Benchmarks")`), BenchmarkDotNet 0.15.8,
`Microsoft.Data.Sqlite`, and `SQLitePCLRaw.bundle_e_sqlite3`.

Methodology for engine comparisons is in
`benchmarks/SatsaviDB.Benchmarks/README.md`; read it before publishing any
SatsaviDB vs SQLite number. Gate scripts and thresholds are in
[../qualification/benchmarks-and-perf-gates.md](../qualification/benchmarks-and-perf-gates.md)
and [../qualification/soak-and-scale.md](../qualification/soak-and-scale.md).

## Entry points

`Program.Main` in `Harness/Program.cs` picks a mode from the arguments:

| Argument | Mode | Code |
| --- | --- | --- |
| `--scale` | Scale qualification | `Qualification/ScaleQualification.cs`, `ScaleQualification.Run` |
| `--benchmarkdotnet` | BenchmarkDotNet `BenchmarkSwitcher` over the assembly; other args go to BDN | `Microbenchmarks/*.cs` |
| anything else | SQL harness | `Harness/Program.cs`, `BenchmarkOptions.Parse` |

```bash
P=benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj
dotnet run --project $P -c Release -- --list --scenario join          # list cases
dotnet run --project $P -c Release -- --scenario indexed_point --sqlite --runs 3
dotnet run --project $P -c Release -- --benchmarkdotnet --filter '*Concat*' --job short
dotnet run --project $P -c Release -- --scale --rows 10000 --output perf-results/scale/x.json
```

## SQL harness

Cases are `BenchmarkCase` records declared inline in `Program.Main`, each with a
category, scenario name, SQL, and flags (`PreparedStatement`, `NonQuery`,
`ParameterizedWrite`, `CompareSqlite`, `WalBatchedCommit`, `ConcurrentWrite`,
`TypedConsume`, `Utf8Consume`, `MinimumRows`, and others). Categories include
`scan`, `point`, `index`, `predicate`, `join`, `aggregate`, `compound`, `cte`,
`subquery`, `window`, `sort`, `json`, `function`, `write`, `transaction`,
`constraint`, `wal`, `recovery`, `concurrency`, `pagecache`, `btree`, `schema`,
`parser`, `record-codec`, `vdbe`, `virtual`, `large-record`, `free-space`,
`metadata`, `allocation`, and `decompose`.

### Options

Each flag has an environment-variable fallback (`SATSAVI_BENCH_*`).

| Flag | Env var | Default |
| --- | --- | --- |
| `--rows` | `SATSAVI_BENCH_ROWS` | 10000 |
| `--iterations` | `SATSAVI_BENCH_ITERATIONS` | 10 |
| `--warmup` | `SATSAVI_BENCH_WARMUP` | 2 |
| `--min-warmup-ms`, `--min-sample-ms` | `SATSAVI_BENCH_MIN_WARMUP_MS`, `SATSAVI_BENCH_MIN_SAMPLE_MS` | 0 |
| `--runs` | `SATSAVI_BENCH_RUNS` | 1 |
| `--scenario` (alias `--category`) | `SATSAVI_BENCH_SCENARIO` | all; comma-separated names or categories, `*` or `all` |
| `--list` | none | print `category,scenario,sqlite,prepared,minimum_rows,sql` and exit |
| `--sqlite` / `--no-sqlite` | `SATSAVI_BENCH_SQLITE` | off |
| `--engine` | `SATSAVI_BENCH_ENGINE` | `both` (`satsavi`, `sqlite`) |
| `--storage` | `SATSAVI_BENCH_STORAGE` | `memory` (`file` uses a temp `satsavidb-bench-<guid>` folder) |
| `--journal` | `SATSAVI_BENCH_JOURNAL` | `rollback` (`wal`) |
| `--synchronous` | `SATSAVI_BENCH_SYNCHRONOUS` | `FULL` |
| `--cache-size` | `SATSAVI_BENCH_CACHE_SIZE` | engine default |
| `--instrument-vfs` / `--no-instrument-vfs` | `SATSAVI_BENCH_INSTRUMENT_VFS` | off; wraps storage in `CountingVfs` |
| `--writers` | `SATSAVI_BENCH_WRITERS` | `4` |
| `--group-commit-delay-ms`, `--group-commit-max-batch` | `SATSAVI_BENCH_GROUP_COMMIT_DELAY_MS`, `SATSAVI_BENCH_GROUP_COMMIT_MAX_BATCH` | -1, 64 |

Rules enforced by the harness:

- WAL batched-commit, checkpoint, recovery-open, and concurrent-write cases only
  run with `--storage file --journal wal` (`BenchmarkOptions.ShouldRun`).
- If `--rows` is below a selected case's `MinimumRows`, it prints the
  requirement to stderr and exits 2.
- `concurrent_autocommit_w<n>` reopens the file after each run and fails unless it holds
  `writers * (warmup + iterations)` rows and passes `PRAGMA integrity_check`
  (`ValidateSatsaviConcurrentWrites`); `validation_rows` is that count and `validation_checksum`
  combines `total(writer)` and `total(sequence)`. This runs after the measurement window.

### Output

A settings line (`SQL benchmarks | rows=... filter=...`), then CSV with header:

`engine, category, scenario, run, iterations, rows, total_ms, avg_ms, p95_ms,
p99_ms, rows_per_sec, allocated_bytes, gen0, gen1, gen2, vfs_read_calls,
vfs_write_calls, vfs_sync_calls, vfs_full_sync_calls, vfs_bytes_read,
vfs_bytes_written, vfs_max_file_size, validation_rows, validation_checksum`

Data lines start with `satsavi,` or `sqlite,`. `tools/production-benchmark-gate.ps1`
and `tools/perf-summary.ps1` parse this format; keep the columns stable or update
both scripts.

## SQLite comparison rules

Summarized from `benchmarks/SatsaviDB.Benchmarks/README.md`:

- Use `tools/perf-summary.ps1`. Default isolation is one process per scenario
  and engine, 32 warmups, 7 samples, discard 2, median of 5; launch order
  alternates.
- A measurement is stable only if MAD and retained-sample drift are both within
  5%; unstable results are inconclusive and excluded from rankings.
- Both engines enable foreign keys, get the same cache size, analyze equivalent
  schemas, and use the same materialization path. SQLite allocations cover only
  the managed provider.
- Row counts must match across samples and result checksums must match between
  engines (unordered multiset unless SQL fixes the order).
- Do not add a workload until a cross-engine checksum sweep passes. The
  `COUNT(DISTINCT ...)` scenarios (`distinct_aggregate`,
  `prepared_distinct_aggregate`, `group_by_count_distinct`) are ranked again;
  their checksums matched SQLite at 1,000 and 10,000 seed rows (2026-12-12).
  To recheck: `tools/perf-summary.ps1 -Rows 1000 -Scenario
  "distinct_aggregate,prepared_distinct_aggregate,group_by_count_distinct"`.
- Baselines are valid only with an identical machine, runtime, settings, seed
  size, and method fingerprint. Report 10,000, 100,000, and 1,000,000 seed rows
  separately.
- Cases with `CompareSqlite: false` are SatsaviDB-only and stay in reports.

## Microbenchmarks

BenchmarkDotNet classes in `benchmarks/SatsaviDB.Benchmarks/Microbenchmarks`
(for example `ApiSurfaceBenchmarks` is `[MemoryDiagnoser]`). Unverified: the
Area column is inferred from class names, except the two allocation-review rows.

| Class | `[Benchmark]` methods | Area |
| --- | --- | --- |
| `ApiSurfaceBenchmarks` | 8 | Public API hot paths |
| `BlobReaderBenchmarks` | 2 | Blob reads |
| `CompoundRowEqualityBenchmarks` | 2 | Compound select row equality |
| `ConcatBenchmarks` | 2 | String concatenation (allocation review finding 1) |
| `EphemeralCursorStoreBenchmarks`, `EphemeralRecordArenaBenchmarks` | 2, 2 | Ephemeral tables |
| `JsonTableCursorBenchmarks` | 2 | JSON table functions |
| `LinqAlternativeBenchmarks`, `ListAlternativeBenchmarks` | 6, 20 | Alternatives found by the LINQ and List audits |
| `PatternKernelBenchmarks`, `SorterPatternBenchmarks`, `SorterStateBenchmarks` | 2, 3, 1 | LIKE/GLOB kernels and sorter |
| `StringCreateBenchmarks` | 12 | String creation |
| `Utf8ConversionCacheBenchmarks` | 2 | UTF-8 cache (allocation review finding 2). The pre-review LRU cache is kept as the private `OriginalUtf8ConversionCache` so the baseline stays measurable after the production cache changes |

BDN output goes to `BenchmarkDotNet.Artifacts/` (git-ignored). Historical BDN
results are recorded in [../perf/allocation-review/README.md](../perf/allocation-review/README.md).

## Scale qualification

`ScaleQualification.Run` builds or reuses a large database and writes a JSON
report (`ScaleReport`). Defaults: 1,000,000 rows, batch 10,000, payload 128
bytes, 5,000 point operations, 100 opens, 8,000 concurrent reads and 800 writes,
8 readers and 8 writers. Flags and modes are listed in
[../qualification/soak-and-scale.md](../qualification/soak-and-scale.md); use
`tools/scale-qualification.ps1` for the supported profiles.

## Output locations

`BenchmarkDotNet.Artifacts/`, `perf-results/`, `traces/`, and `artifacts/` are
git-ignored. Do not commit raw traces, databases, or generated reports;
summarize stable evidence in `docs/`.
