# Benchmark and performance gates

Both scripts drive the harness in `benchmarks/SatsaviDB.Benchmarks` (see
[../modules/benchmarks.md](../modules/benchmarks.md)). Unit-level allocation
limits live in `tests/SatsaviDB.Tests/Performance` (see
[../testing.md](../testing.md#allocation-baselines)).

## `tools/production-benchmark-gate.ps1`

File-backed WAL measurements with VFS instrumentation, checked against fixed
budgets. SatsaviDB only (`--no-sqlite`).

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Configuration` | `Release` | Build configuration |
| `-Rows` | `2000` | Seed rows (`--rows`) |
| `-Iterations` | `200` | Iterations for the query scenarios |
| `-ConcurrentOperations` | `256` | Total operations split across writers |
| `-SkipTiming` | off | Skip p99 latency and throughput limits; allocation-per-commit limits get 10% headroom |
| `-TimingProfile` | `Strict` | `Strict` enforces the budgets below exactly. `HostedRunner` multiplies p99 limits by 3, throughput minimums by 0.33 and allocation-per-commit limits by 1.10. Cannot be combined with `-SkipTiming` |
| `-ResultsFile` | empty | Also writes the raw harness output (settings lines and CSV) to this path |
| `-NoBuild` | off | Skip building the benchmark project |

Runs:

1. One harness process: `--warmup 32 --runs 7 --storage file --journal wal
   --instrument-vfs` over `indexed_point`, `batched_commit`, `checkpoint`,
   `order_by_text_prepared_step`, `json_extract_prepared_step`,
   `fts_match_prepared_step`, `union_distinct`, `except`, `group_by`,
   `group_by_having`, `update_secondary_indexed`, `delete_secondary_indexed`.
2. `concurrent_autocommit` with `--writers` 1, 2, 4, 8, 16, 32 (iterations
   `ceil(ConcurrentOperations / writers)`, warmup `max(4, ceil(128 / writers))`,
   7 runs each).

Only CSV lines starting `satsavi,` are parsed (24 columns, the harness output
format). Seven-run medians are compared, except where noted as every run.

### Budgets

| Check | Scope | Limit |
| --- | --- | --- |
| Median p99 latency (ms), timing mode only | `indexed_point` 2; `batched_commit` 20; `checkpoint` 40; `order_by_text_prepared_step` 10; `json_extract_prepared_step` 6; `fts_match_prepared_step` 5; `union_distinct`, `except`, `group_by`, `group_by_having` 2; `update/delete_secondary_indexed` 8; `concurrent_autocommit_w1..w32` 10, 15, 30, 75, 150, 300 | upper bound |
| Median throughput (commits/s), timing mode only | `concurrent_autocommit_w1..w32`: 300, 500, 700, 600, 400, 250 | lower bound |
| Median allocated bytes per commit | `w1..w32`: 650, 1300, 1300, 1350, 1750, 2300 (x1.10 with `-SkipTiming` or `-TimingProfile HostedRunner`) | upper bound |
| Median VFS reads per commit | `w1..w32`: 2.5, 3.25, 3.25, 3.25, 5.0, 8.0 | upper bound |
| Median syncs per commit | writers >= 4 | must be < 1 (group commit batches) |
| Every sync is a full sync | every concurrent run | `vfs_full_sync_calls == vfs_sync_calls > 0` |
| WAL write calls | every concurrent run | `<= commits + max(16, commits / 10)` |
| Max file size | every run | <= 64 MiB |
| Median allocated bytes per operation | `order_by_text_prepared_step` 5000; `json_extract_prepared_step` 216667; `fts_match_prepared_step` 10000; `union_distinct` 2200; `except` 1667; `group_by` 4500; `group_by_having` 4600; `update_secondary_indexed` 4000; `delete_secondary_indexed` 4667 | upper bound |
| Exact row counts | query scenarios (for example `union_distinct` 32 per iteration) | equal |
| Changed rows | `update/delete_secondary_indexed` | within `floor..ceil(Rows / 257) * iterations` |
| VFS reads per changed row | `update/delete_secondary_indexed` | median <= 3.5 |
| Validation consistency | every scenario | one (`validation_rows`, `validation_checksum`) pair across runs |

Pass: no failures; prints `Production benchmark gate passed for <n> measurements (<mode>).`
where `<mode>` is `timing skipped` or `timing profile <name>`.
Failures print `ERROR: ...` lines and exit 1. Artifacts: console only.

CI: `file-performance` job in `production-gates.yml` (ubuntu, 15-minute timeout)
runs `-SkipTiming` because hosted runners are throttled; it blocks merges. The
separate `file-performance-timing` job runs `-TimingProfile HostedRunner
-ResultsFile artifacts/benchmarks/timing.csv` with `continue-on-error: true`, so
timing regressions are visible without blocking. The `Strict` budgets are
enforced only on a controlled machine. `release-candidate-gate.ps1` passes
`-SkipTiming` or `-TimingProfile` through.

Local runs on 2026-12-12 (macOS arm64, other builds running on the same host):
`-SkipTiming` passed; the strict run failed `concurrent_autocommit_w8` median
allocation (1371 bytes/commit against 1350), and a `HostedRunner` run failed
`fts_match_prepared_step` p99 (24 ms against 15 ms) while its seven runs ranged
from 3.7 to 43.5 ms. Neither limit was changed.

## `tools/perf-summary.ps1`

Repeatable SatsaviDB vs SQLite comparison and regression report. Methodology
(isolation, warmup, MAD and drift stability, checksum validation, baseline
fingerprints) is described in `benchmarks/SatsaviDB.Benchmarks/README.md`.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Rows`, `-Iterations`, `-Warmup` | `10000`, `10`, `32` | Harness sizing |
| `-MinimumWarmupMilliseconds`, `-MinimumSampleMilliseconds` | `500`, `500` | Time floors |
| `-Runs`, `-DiscardRuns` | `7`, `2` | Samples and startup samples dropped |
| `-Scenario` | `all` | Scenario or category filter (comma-separated) |
| `-Storage`, `-Journal`, `-Synchronous`, `-CacheSize` | `memory`, `rollback`, `FULL`, unset | Database settings passed to both engines |
| `-InstrumentVfs` | off | Add VFS counters |
| `-IsolationMode` | `scenario` | `none`, `scenario`, `sample` |
| `-OutputDir` | `perf-results` | Output folder |
| `-InputCsv` | empty | Re-summarize an existing CSV instead of running |
| `-BaselineCsv`, `-RegressionThresholdPercent`, `-FailOnRegression` | empty, `15`, off | Regression check against a prior summary CSV |
| `-StabilityThresholdPercent`, `-FailOnUnstable` | `5`, off | Stability gate |
| `-ValidateRows` | `$true` | Fail on result row or checksum mismatch |

Outputs in `-OutputDir`: `bench-<yyyyMMdd-HHmmss>.log`, `.csv`, `.summary.csv`,
`.report.md`. Fails when validation mismatches exist (if `-ValidateRows`), when
regressions exceed the threshold (with `-FailOnRegression`), when no baseline row
has an identical fingerprint (with `-FailOnRegression` and `-BaselineCsv`), or on
unstable measurements (with `-FailOnUnstable`).

CI: none. Runtime grows with the number of scenarios and the isolation mode;
`sample` launches one process per scenario, engine, and sample.
