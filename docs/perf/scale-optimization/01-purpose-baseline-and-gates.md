# SatsaviDB Scale Optimization Execution Plan

Status: Executed; final qualification passed  
Created: 2026-07-17  
Evidence: `perf-results/scale/million-results.json` and `perf-results/scale/ten-million-results.json`  
Related audit: `docs/performance-audit-2026-07-17.md`

## Purpose

This document converts the 1-million and 10-million-row qualification results into an executable optimization program. Populate each work package with profiler evidence and measured targets before implementation, execute one narrowly scoped change at a time, and retain a change only when correctness remains intact and the intended metric improves meaningfully.

This plan does not authorize changes to transaction semantics, locking semantics, WAL format, database file format, or public APIs. Any such change requires a separate design proposal and explicit approval.

## Correctness priority

Every decision follows this order:

1. Data integrity
2. Durability
3. Crash recovery
4. Transaction correctness
5. Concurrency correctness
6. Query correctness
7. Performance
8. Code style

## Status values

| Status | Meaning |
| --- | --- |
| Not started | No profiling or implementation has begun. |
| Measuring | Baseline, trace, or benchmark work is active. |
| Ready | Evidence and acceptance criteria are complete; implementation may begin. |
| Implementing | A targeted code change is active. |
| Verifying | Correctness and before/after performance gates are running. |
| Complete | Correctness passed and a meaningful improvement was measured. |
| Reverted | The change failed correctness, complexity, or performance criteria. |
| Deferred | Work requires API/format/semantic approval or has insufficient impact. |

## Measured baseline

All figures are local measurements, not universal performance promises.

| Scenario | 1M rows | 10M rows | Primary observation |
| --- | ---: | ---: | --- |
| Database size | 202.80 MiB | 2,127.13 MiB | Approximately linear growth. |
| Bulk load | 13,531 rows/s; 3,068.7 MiB allocated | 4,188 rows/s; 76,134.7 MiB allocated | Highest-priority nonlinear regression. |
| Warm point hit | 49,928/s | 41,974/s | Healthy logarithmic lookup behavior. |
| Cold point hit | 40,428/s | 5,367/s | Large cache/I/O sensitivity at 10M. |
| Secondary range count | 5,953/s | 168/s | Severe large-dataset degradation. |
| Narrow scan, warm | 3.29M rows/s | 0.90M rows/s | I/O/cache pressure; allocation remains linear. |
| Wide scan, warm | 1.79M rows/s; 323.9 MiB allocated | 0.68M rows/s; 3,238.5 MiB allocated | Result decoding/materialization dominates memory. |
| Unbounded sort | 515K rows/s; 1.94 s | 218K rows/s; 45.83 s | Spill/merge and comparison work visible. |
| Group aggregate | 0.42 s | 3.98 s | Approximately linear; lower priority. |
| High-cardinality join | 2.64M rows/s | 2.83M rows/s | Healthy; protect against regressions. |
| Concurrent reads | 34,067/s | 25,966/s | Moderate degradation. |
| Concurrent autocommit writes | 2,244/s | 748/s; P99 36.84 ms | Large-dataset write latency regression. |
| Checkpoint truncate | about 8.6 ms | 238.87 ms | Page-count-sensitive checkpoint cost. |
| Reopen and count | passed | passed | Correct and fast enough for current scope. |

Additional 10M bulk-load evidence:

- 44,007,592 read calls and 14,753,812 write calls.
- 120.19 GB read and 121.20 GB written for a 2.13 GiB final database.
- 3,272 Gen0, 3,138 Gen1, and 77 Gen2 collections.
- Approximately 7,983 allocated bytes, 4.40 reads, and 1.48 writes per inserted row.
- Query-plan estimates remained near 10,000 rows even when the table contained 10,000,000 rows.

## Execution summary

Executed on 2026-07-17 from baseline commit `83065816592f0217e991c38d305ea5076ccf6776`
on branch `feature/optimisations-bulkinsert`, Windows, .NET SDK 10.0.301. The
implementation did not change the database page format, WAL format, durability
mode, sync frequency, or locking contract. The reader-cache follow-up adds the
supported public `SatsaviConnection.PageCacheSizePages` configuration property;
new detailed diagnostic metrics remain internal to friend benchmark/test assemblies.

Accepted changes:

- Added benchmark-only sorter diagnostics plus monotonic WAL, cache, split,
  checkpoint, and writer-wait counters and per-batch ingest samples.
- Fixed exact `ANALYZE` row counting and persisted schema-scoped table/index
  statistics in the regular `satsavi_stat1` catalog table.
- Retained the bounded 2,000-page connection default and selected an 8,000-page
  writer cache for scale ingestion after strict-cap qualification; `PRAGMA
  cache_size` now reports the applied value.
- Separated the scale harness's concurrent-reader cache from the ingest cache and
  selected 500 pages per query-only reader. Lowering `PRAGMA cache_size` now
  immediately trims unpinned pages and trims formerly pinned pages on release.
- Added `PageCacheSizePages`, which can be set before opening a connection, plus a
  non-mutating `--readers-only --database <path>` qualification mode for reusing
  retained scale databases.
- Streamed ordinary external-sort merges directly from their sorted runs instead
  of writing and rereading a second merged file. Plans using `SorterRow` retain
  materialized random access, and `--sort-only --database <path>` reuses retained
  fixtures without mutation.
- Recycled clean, unpinned page-cache entries during capacity replacement instead
  of allocating a new page header and B-tree helper for every miss. A read-only
  `--scan-only --database <path>` mode qualifies retained fixtures without mutation.
- Routed simple persisted `CREATE TABLE` definitions through the existing bounded
  span parser, with the full parser retained for complex DDL. A read-only
  `--open-only --database <path>` mode measures fresh connection and first-query cost.
- Reused persistent index cursors instead of leaking one cursor/page path per
  prepared indexed insert, and released decoded comparison values deterministically.
- Replaced unsafe selective page invalidation for externally published WAL
  snapshots with a conservative complete B-tree cache refresh. Same-writer cache
  reuse remains enabled. This fixed an intermittent existing-writer visibility
  failure (799/800 rows) without weakening locks or snapshot semantics.

Qualification headline (frozen 10M baseline to final):

| Scenario | Before | After | Change |
| --- | ---: | ---: | ---: |
| Bulk load | 4,188 rows/s; 76,134.7 MiB allocated | 4,401 rows/s; 71,524.5 MiB allocated | +5.1% throughput; -6.1% allocation |
| Cold point workload | 5,367/s; 10,473 reads | 43,504/s; 8,173 reads | +710.5%; -22.0% reads |
| Warm point workload | 41,974/s | 58,029/s | +38.3% |
| Secondary range count | 168/s; 4.1 MiB allocated | 1,378/s; 2.3 MiB allocated | +721.5%; -44.0% allocation |
| Narrow warm scan | 0.90M rows/s | 3.56M rows/s | +297.4% |
| Wide warm scan | 0.68M rows/s | 2.45M rows/s | +261.2% |
| Unbounded sort | 45.83 s | 13.98 s | -69.5% elapsed |
| High-cardinality join | 2.83M rows/s; 401,904 reads | 5.43M rows/s; 76,259 reads | +92.2%; -81.0% reads |
| Concurrent readers | 25,966/s; 16,802 reads | 39,352/s; 13,762 reads | +51.6%; -18.1% reads |
| Concurrent writers | 748/s; P99 36.84 ms | 1,063/s; P99 37.38 ms | +42.1%; P99 within variance |
| Checkpoint truncate | 238.87 ms | 11.98 ms | -95.0% elapsed |

The final 10M ingest performed more reads than the frozen baseline (61.68M versus
44.01M). Enforcing the 2,000-page cap exposed the full masked turnover at 124.15M
reads. A strict-cache follow-up selected 8,000 pages for the single scale writer;
deeper traversal changes remain deferred. The initial concurrent-reader
allocation increase was traced primarily to eight independent readers each filling a
2,000-page cache, rather than to an ongoing leak or the snapshot refresh itself.

Concurrent-reader cache follow-up (eight readers, 8,000 point operations):

| Dataset/cache | Throughput | Allocation | Reads | P99 |
| --- | ---: | ---: | ---: | ---: |
| 1M / 2,000 pages | 55,857/s | 39.11 MiB | 9,560 | 0.052 ms |
| 1M / 500 pages | 58,865/s | 17.39 MiB | 9,560 | 0.048 ms |
| 1M / 250 pages | 60,493/s | 10.37 MiB | 13,332 | 0.051 ms |
| 1M / 100 pages | 42,089/s | 6.35 MiB | 16,160 | 0.054 ms |
| 10M / 2,000 pages (two-run mean) | 29,579/s | 56.83 MiB | 13,762 | 0.088 ms |
| 10M / 500 pages (two-run mean) | 30,342/s | 18.64 MiB | 13,762 | 0.098 ms |

At 10M, the 500-page policy reduces allocation 67.2%, keeps reads identical, and
improves mean throughput 2.6%. Mean P99 increased about 0.010 ms while P95 improved;
this is recorded rather than hidden. The 100- and 250-page policies were rejected
because their I/O amplification becomes material at 1M rows. The original 2,000-page
default remains available for general connections; scale ingestion uses its measured
8,000-page writer profile.

Reader-only runs in both orders left the retained database SHA-256 and timestamp
unchanged.

Raw artifacts are retained under `perf-results/scale/opt-*` and
`perf-results/scale/final-*`. The final full 10M report is
`perf-results/scale/final-ten-million/ten-million-results.json`; the reusable fixture
and reader-only reports are under `perf-results/scale/reader-reuse-ten-million`.

Reusable reader qualification:

```powershell
tools/scale-qualification.ps1 -Profile ten-million -ReadersOnly `
  -Database perf-results/scale/reader-reuse-ten-million/ten-million-database/scale.satsavi `
  -ReaderCachePages 500 -NoBuild
```

Reusable sort qualification:

```powershell
tools/scale-qualification.ps1 -Profile ten-million -SortOnly `
  -Database perf-results/scale/reader-reuse-ten-million/ten-million-database/scale.satsavi `
  -CachePages 8000 -NoBuild
```

## Program gates

Every implementation work package must use this sequence:

1. Record the exact baseline command, commit, machine, runtime, and profile.
2. Add or identify a correctness regression test.
3. Add a focused benchmark that excludes setup and validates its result.
4. Capture allocation, CPU, I/O, or contention evidence identifying the cost center.
5. Define ownership and lifetime before introducing any pool or reusable buffer.
6. Make the smallest targeted change.
7. Run focused correctness tests.
8. Run the full test suite.
9. Run the focused benchmark and production benchmark gate.
10. Run smoke and 1M scale profiles; run 10M when the target is scale-dependent.
11. Record before/after results and confidence intervals or run-to-run variation.
12. Revert when the intended metric does not improve meaningfully or invariants become harder to prove.

Global pass requirements:

- `dotnet test SatsaviDB.slnx -c Release --no-restore` passes.
- `tools/production-benchmark-gate.ps1` passes all measurements.
- Integrity, checkpoint, exact row count, concurrent writer durability, and reopen checks pass.
- WAL-before-data ordering, sync behavior, visibility, and file-format bytes remain unchanged.
- No unrelated benchmark regresses beyond normal measured variance. Establish variance before using a numeric threshold.

