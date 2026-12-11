# Benchmark architecture

`SatsaviDB.Benchmarks` is the single maintained benchmark project.

| Directory | Ownership |
| --- | --- |
| `Harness` | Command-line SQL benchmark runner and production-gate measurements |
| `Qualification` | Large scale and release-qualification workloads |
| `Microbenchmarks` | BenchmarkDotNet component and allocation benchmarks |

Use the repository scripts as stable entry points:

- `tools/production-benchmark-gate.ps1` for release allocation and latency gates;
- `tools/scale-qualification.ps1` for smoke, million-row, and ten-million-row profiles;
- `tools/perf-summary.ps1` for repeatable reports;
- `dotnet run --project benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj -c Release -- --benchmarkdotnet`
  for BenchmarkDotNet filters.

Generated output belongs in `BenchmarkDotNet.Artifacts`, `perf-results`, `traces`,
or `artifacts`. These directories are intentionally ignored. Do not commit raw
traces, databases, test results, or generated benchmark reports; summarize stable
evidence in `docs` instead.

## Repeatable comparison methodology

Use `perf-summary.ps1` for engine comparisons. Its default methodology runs each
scenario and engine in a separate process, performs 32 warmup iterations, collects
seven samples, discards the first two startup samples, and reports the median of
the five retained samples. Stability requires both MAD and retained-sample drift
to stay within 5% for every measured engine. Engine launch order is alternated
across scenarios (and across samples in `sample` isolation) to balance thermal and
scheduling order effects. Unstable measurements are marked inconclusive
and excluded from win/loss and regression rankings. Allocations are normalized per
measured operation. Eligible read, prepare, and qualified prepared-write warmup paths
target at least 500 ms by default. Read and prepare measurements choose a fixed
iteration count before allocation
measurement so the timing sample buffer is outside the allocation boundary. This
ensures sub-millisecond
operations reach steady state and are not dominated by timer granularity or brief
scheduler interruptions. Qualified prepared writes use the same deterministic
100,000-operation measurement floor for both engines rather than engine-specific
adaptive counts. SatsaviDB qualified writes use typed parameter setters so the
measurement represents the allocation-conscious prepared API rather than boxed
`object` assignment. Prepared reads and writes warm the same execution path that is
measured. Destructive write samples are capped at their meaningful row/key count so
completed deletes cannot turn the remainder of a sample into no-op timings. Stateful
write tables are restored before warmup, validation, and each measured run.

```powershell
tools/perf-summary.ps1 `
  -Scenario "prepared_rowid_range_join,prepared_composite_index_join_step" `
  -Rows 10000 -Iterations 500 -Warmup 100 -Runs 7 -DiscardRuns 2 `
  -MinimumWarmupMilliseconds 500 -MinimumSampleMilliseconds 500 `
  -IsolationMode scenario -OutputDir perf-results/join-baseline
```

Isolation modes:

- `none`: one legacy process for the entire selected suite;
- `scenario`: one process per scenario and engine (the default);
- `sample`: one fresh process per scenario, engine, and sample for the strongest
  isolation at the highest runtime cost.

The summary CSV can be used as a regression baseline only when its machine, runtime,
database settings, seed size, and measurement-method fingerprint exactly match the
new run. The following command writes
the new report and fails if a retained SatsaviDB median is more than 15% slower:

```powershell
tools/perf-summary.ps1 `
  -Scenario join -Rows 10000 -Iterations 500 `
  -BaselineCsv perf-results/join-baseline/bench-YYYYMMDD-HHMMSS.summary.csv `
  -RegressionThresholdPercent 15 -FailOnRegression
```

Reports include runtime, OS, architecture, CPU information, git revision, database
settings, retained sample counts, p95/p99 medians, MAD%, retained-sample drift,
rows per operation, and managed bytes per operation. Pass `-FailOnUnstable` in CI
when inconclusive measurements should fail the job. The summary CSV exposes
`stable`, `stability_notes`, `comparison_kind`, and `benchmark_fingerprint` for
machine-readable qualification. An unstable or differently configured baseline is
never used for regression claims. Satsavi-only scenarios remain in the report rather
than being silently dropped. Comparable SatsaviDB and SQLite scenarios must have
consistent row counts across retained samples and must return matching value
checksums when the harness can instrument the result. Result checksums treat rows as
an unordered multiset unless SQL explicitly establishes order. Both engines enable
foreign keys, receive the requested cache size, analyze equivalent schemas, and use
the same result materialization path. SQLite allocation numbers cover its managed
.NET provider only; native SQLite allocations are outside the measurement boundary.

Scenarios whose names encode a fixed workload size declare a minimum seed size. The
harness rejects an undersized run instead of publishing a misleading `100k` or
offset/point result over too few rows.

Do not add a workload merely because both providers can execute its SQL text. A
cross-engine result-checksum sweep is required first; measuring an incorrect or
non-equivalent result is not a performance comparison. `COUNT(DISTINCT ...)`
returned to the rankings (`distinct_aggregate`, `prepared_distinct_aggregate`,
`group_by_count_distinct`) once its NULL and DISTINCT semantics were covered by
the SQLite semantic differential tests; the three scenarios produced matching
SatsaviDB and SQLite result checksums at 1,000 and 10,000 seed rows.

For release evidence, run separate reports at 10,000, 100,000, and 1,000,000 seed
rows. Do not combine those sizes into one statistic or compare results produced on
different machines as if they were a regression series.
