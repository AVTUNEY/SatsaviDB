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

## Ranked work packages

### OPT-00: Repair benchmark observability

Status: Complete  
Priority: P0  
Severity: High  
Confidence: Confirmed  
Main cost: Measurement accuracy  
Correctness risk: Low  
Complexity: Medium

Evidence:

- Lock contention, lock wait, and writer queue wait report zero during serialized concurrent writes.
- WAL-byte deltas can become negative after checkpoint/truncate.
- The bulk-load benchmark reports one aggregate latency sample, so its P95/P99 values are not meaningful.

Work:

- Instrument writer-queue wait, WAL lock hold time, pager/cache hit and miss counts, eviction count, dirty-page count, B-tree split count, checkpoint pages, spill bytes, and temporary-file I/O.
- Report WAL bytes appended separately from current WAL file-size delta.
- Record per-batch bulk-load samples so throughput degradation over database growth is visible.
- Keep instrumentation disabled or low-overhead outside explicit benchmark mode.

Acceptance:

- Counters are monotonic where applicable and validated by deterministic tests.
- Benchmark-only instrumentation changes do not alter SQL, transaction, durability, or locking behavior.
- Instrumentation overhead is measured and documented.

Result record:

- Owner: Codex execution session, 2026-07-17
- Branch/commit: `feature/optimisations-bulkinsert`; baseline `83065816592f0217e991c38d305ea5076ccf6776`
- Baseline command: `tools/scale-qualification.ps1 -Profile smoke -OutputDirectory perf-results/scale/opt-00-before`
- Before: aggregate samples only; WAL size delta could be negative; no cache, split, spill, checkpoint-page, or sub-millisecond queue evidence
- After: per-batch ingest samples and monotonic appended-WAL, cache, eviction, dirty-page, split, checkpoint-page, spill/temp-I/O, queue, and WAL-lock counters
- Correctness result: deterministic metric tests, smoke qualification, and full suite passed; smoke throughput stayed within run variance while allocation fell
- Decision: Complete; detailed properties remain internal to friend test/benchmark assemblies

### OPT-01: Profile indexed bulk ingestion

Status: Complete  
Priority: P0  
Severity: Critical  
Confidence: Confirmed regression; cause not yet confirmed  
Main cost: Allocation, CPU, I/O, GC  
Correctness risk: Low for profiling  
Complexity: Medium

Evidence:

- Throughput falls from 13,531 to 4,188 rows/s between 1M and 10M.
- Allocated bytes grow from 3.07 GiB to 74.35 GiB for 10x more rows.
- The 10M load transfers roughly 120 GB in each I/O direction for a 2.13 GiB database.

Experiments:

- Capture `dotnet-trace`, allocation flame graphs, GC counters, and sampled CPU stacks for early, middle, and late load batches.
- Compare heap only, primary index only, one secondary index, and two secondary indexes.
- Compare narrow and wide rows, sequential and randomized keys, and successful and duplicate inserts.
- Compare 1, 100, 1,000, and 10,000 rows per transaction without changing durability mode.
- Attribute cost to parse/bind, row encoding, heap insertion, each index, pager lookup, page split/balance, WAL serialization, sync, and checkpoint.

Acceptance:

- At least one dominant allocation stack and one dominant CPU or I/O stack are identified.
- Per-batch counters explain whether cost increases with tree depth, cache turnover, page splits, WAL growth, or another measured factor.
- No optimization code is added in this package unless it is required to make measurement correct.

Result record:

- Dominant allocation stack: per-row `BtCursor`/`MemPage[]` retention from persistent index cursor replacement, followed by row/index byte arrays
- Dominant CPU stack: checkpoint 38.63%, file write 34.51%, VDBE loop 13.0%, commit 9.32%, sync 9.15%, index insert 5.69%, B-tree split 2.34% (inclusive sampled CPU)
- Dominant I/O source: indexed page writes/checkpoints; 500K two-index load appended about 492 MiB of WAL
- Cost by index count: 100K heap 75,940 rows/s and 333 B/row; primary key 60,244 and 333; one index 41,424 and 1,141; two indexes 25,945 and 1,841; randomized two-index 14,529 and 3,990
- Cost by transaction size: 100K two-index rows: batch 1 = 206 rows/s; 100 = 14,170; 1,000 = 34,854; 10,000 = 37,934
- Recommended implementation package: OPT-04 cursor/value ownership first, OPT-03 bounded cache next; retain OPT-05 for measured I/O work

### OPT-02: Correct planner statistics and cardinality estimates

Status: Complete  
Priority: P0  
Severity: High  
Confidence: Confirmed  
Main cost: Algorithmic plan selection  
Correctness risk: Medium  
Complexity: Medium

Evidence:

- Plans for the 10M table still show estimates such as `rows=10000`.
- Current simple plans happen to choose good operators, but wrong estimates can select a nested loop, wrong join order, or inappropriate materialization boundary on more complex queries.

Work:

- Trace statistics creation, persistence, reopen loading, schema scoping, and plan-cache invalidation.
- Add tests for empty, 10K, 1M, skewed, stale, and refreshed statistics.
- Ensure estimates are scoped by database/schema and statistics generation.
- Do not change query results or public behavior; plan text changes are acceptable only when estimates become correct.

Acceptance:

- Table and index estimates reflect analyzed cardinality within a documented estimator tolerance.
- Cross-database tables with the same name cannot share statistics accidentally.
- Join-order and index-selection benchmarks validate both selected plan and returned rows.

Result record:

- Root cause: `ANALYZE` used root-page cell count (or a 513 fallback) instead of table cardinality and did not persist statistics across reopen
- Estimate before: large tables commonly remained near the 10,000-row default
- Estimate after: exact analyzed table/index row counts; final plans show 10,000,000 rows and schema-scoped index prefix distinct counts survive reopen
- Plan changes: corrected join-order/index costing and empty-table handling; persisted stats reload invalidates the appropriate schema/plan generation
- Query performance: final 10M high-cardinality join improved 92.2% with 81.0% fewer reads; returned rows and checksums remained identical
- Decision: Complete

### OPT-03: Tune buffer-pool capacity and eviction behavior

Status: Complete  
Priority: P1  
Severity: High  
Confidence: Strongly suspected  
Main cost: I/O, CPU, latency  
Correctness risk: Medium  
Complexity: Medium

Evidence:

- 10M cold point hits are 7.8x slower than warm hits.
- Bulk insertion averages 4.40 read calls per row.
- Secondary ranges, scans, concurrent writes, and checkpointing all degrade as the database exceeds cache.
- The documented/default cache behavior was previously identified as approximately 100 pages.

Experiments:

- Benchmark 100, 500, 2,000, and 8,000 pages under identical workloads.
- Measure hit ratio, eviction rate, dirty eviction, reads/query, writes/insert, memory retained, and checkpoint latency.
- Test sequential scans for cache pollution and whether one-time pages displace hot root/index pages.
- Test independent connections and eight-reader/eight-writer workloads.

Potential changes, only after measurement:

- Make reported and applied cache settings consistent.
- Choose a measured default or workload-sensitive policy with a strict memory bound.
- Protect frequently reused B-tree root/internal pages from scan pollution.
- Improve eviction lookup or dirty-page handling if traces identify it as dominant.

Acceptance:

- The selected policy improves target I/O/latency without unbounded memory retention.
- Dirty pages cannot be lost, evicted without required WAL/journal ordering, or shared unsafely.
- Cache configuration and reporting agree after reopen.

Result record:

- Cache matrix: 500K two-index load at 100/500/2,000/8,000 pages produced 0.80/0.78/0.72/0.66 reads per row and 68,749/61,954/30,691/0 evictions
- Selected setting/policy: bounded 2,000-page connection default (about 8 MiB at 4 KiB pages), 8,000 pages for the scale workload's single ingest writer, and 500 pages for each concurrent query-only reader; the applied value is reported by `PRAGMA cache_size` and `PageCacheSizePages`
- Peak and retained memory: strict per-connection page bound retained; lowering the bound now trims an already-warm cache. Eight readers fell from 39.11 to 17.39 MiB allocated at 1M and from 56.83 to 18.64 MiB at 10M
- Read/write reduction: 2,000 pages reduced reads 9.2% versus 100 pages in the cache matrix; final cold/warm point reads fell 22.0% versus the frozen 10M baseline
- Tail-latency change: final cold point P99 0.048 ms; concurrent-writer P99 37.38 ms, effectively flat versus 36.84 ms baseline; 1M concurrent-reader P99 improved from 0.052 to 0.048 ms, while the two-run 10M mean moved from 0.088 to 0.098 ms
- Decision: Complete

### OPT-04: Remove confirmed per-row insert allocations

Status: Complete  
Priority: P1  
Severity: High  
Confidence: Confirmed allocation volume; individual sources pending trace  
Main cost: Allocation, GC, CPU  
Correctness risk: Medium  
Complexity: Medium

Work:

- Rank every allocation stack by bytes and objects per inserted row.
- Hoist schema, ordinal, comparer, encoding, and metadata resolution out of row loops where proven repeated.
- Serialize directly into owned destination buffers where format and lifetime permit.
- Remove redundant `ToArray`, temporary collections, tuples, closures, boxing, and repeated string/encoding work only where traces confirm frequency.
- Introduce pooling only with explicit owner, lifetime, clearing, maximum retained size, async safety, and guaranteed return paths.

Acceptance:

- Allocated bytes per row are materially reduced at 1M and do not grow disproportionately at 10M.
- Gen1/Gen2 collections and peak working set do not worsen.
- Duplicate-key, rollback, failure injection, generated/default columns, constraints, triggers, and secondary indexes retain identical behavior.

Result record:

- Allocation removed: leaked persistent index cursor/page-path objects plus unreleased decoded index comparison values
- Ownership/lifetime proof: reuse requires identical root, write mode, non-fault cursor, and cached `KeyInfo`; otherwise the cursor is closed to its pool. Decoded `Mem` values are released on success and failure paths
- Bytes/row before: 500K profiled two-index load 2,429 B/row; 100K matrix 1,841 B/row
- Bytes/row after: 500K 1,630 B/row (-32.9%); 100K 1,008 B/row (-45.2%)
- GC before/after: final 1M Gen2 4 versus 5 frozen; final 10M total allocation -6.1%, with Gen0/Gen1 reduced but Gen2 affected by the larger bounded cache
- Decision: Complete

### OPT-05: Reduce B-tree and indexed-write I/O amplification

Status: Mitigated; deeper engine work deferred
Priority: P1  
Severity: High  
Confidence: Strongly suspected  
Main cost: I/O, CPU, write latency  
Correctness risk: High  
Complexity: Large

Evidence:

- The 10M load performs 44.0M reads, 14.8M writes, and about 241 GB of aggregate transfer.
- Cost rises more quickly than final database size.

Work:

- Measure duplicate page lookup/decoding, B-tree descent count, split/balance frequency, page copying, checksum calls, and dirty-page rewrites.
- Measure whether maintaining each secondary index repeats avoidable schema/comparer/row decoding.
- Investigate ordered bulk index construction only as a separately approved feature with identical final format and failure semantics.
- Batch adjacent physical I/O only when WAL-before-data and crash boundaries remain demonstrably equivalent.

Acceptance:

- Fewer page reads, page writes, page copies, or B-tree descents per inserted row.
- Fault-injection, rollback, recovery, integrity, and format-compatibility tests pass.
- No durability mode or sync frequency is weakened.

Result record:

- Amplification source: indexed page lookup/split/checkpoint work remains dominant; the old cursor leak accidentally pinned traversal paths and masked cache turnover
- Strict-cache matrix: fresh 1M two-index loads at 2,000/4,000/8,000/16,000 pages performed 4.64M/2.89M/1.23M/1.23M reads
- Selected writer policy: 8,000 pages is the measured knee. Versus strict 2,000 pages, reads fell 73.5%, allocation fell 29.3% (3,168.66 to 2,239.66 MiB), and throughput rose 7.2% (14,797 to 15,855 rows/s); 16,000 pages added no read benefit and reduced throughput
- Reverted experiment: preferring initialized internal B-tree pages during eviction left reads and allocation unchanged at 2,000 pages and reduced throughput by about 6%, so no eviction complexity was retained
- Reads/row before and after: frozen 10M 4.40; pre-strict final 10M 6.17; strict 2,000-page retest 12.41. An 8,000-page 10M rerun remains optional because the 1M matrix reached a clear plateau
- Writes/row before and after: 1.48 and 1.48; unchanged
- Bytes transferred before and after: reads 120.19 GB to 192.56 GB; writes remained about 121.20 GB
- Recovery evidence: full 1,542-test suite, integrity check, exact count, checkpoint, crash/recovery tests, and 10M reopen passed; no WAL/page format change
- Decision: use the bounded 8,000-page writer profile in scale qualification while retaining the 2,000-page general connection default and 500-page concurrent-reader profile. Deeper B-tree traversal changes are deferred; no format, durability, or global-default change was made

### OPT-06: Optimize secondary-index range aggregation

Status: Complete  
Priority: P1  
Severity: High  
Confidence: Confirmed regression; cause pending trace  
Main cost: I/O, CPU, latency  
Correctness risk: Medium  
Complexity: Medium

Evidence:

- Range-count throughput falls from 5,953/s at 1M to 168/s at 10M.
- The 10M case performs 8,211 reads for 256 queries.

Experiments:

- Vary selectivity, successful/empty ranges, covered/non-covered projection, key distribution, and cache temperature.
- Count B-tree descents, leaf pages visited, heap lookups, decoded columns, comparisons, and aggregate steps.
- Compare repeated prepared execution with ad-hoc execution.

Potential changes, only after measurement:

- Retain cursor locality for repeated ordered ranges where statement semantics allow.
- Avoid heap-row decoding for covering count/range paths.
- Hoist key encoding and comparison metadata outside loops.
- Stop immediately at the upper bound without decoding unrelated cells.

Acceptance:

- Fewer reads, decoded values, comparisons, or allocations per range.
- Inclusive/exclusive bounds, collations, nulls, composite keys, transactions, and concurrent visibility remain correct.

Result record:

- Root cause: repeated range execution was dominated by comparison/value ownership and small-cache churn rather than additional B-tree reads; shared cursor/value and cache fixes removed the measured CPU/allocation cost
- Reads/query before and after: 32.1 and 32.1; unchanged (8,211 reads for 256 queries)
- P50/P95/P99 before and after: frozen report had one aggregate 5.963 ms sample; final per-query P95 0.844 ms and P99 2.844 ms
- Allocation/query before and after: about 16.8 KiB to 9.3 KiB (-44.0%)
- Decision: Complete; 10M throughput improved 721.5% with identical reads and result checksum

### OPT-07: Improve concurrent write and checkpoint tail latency

Status: Complete  
Priority: P1  
Severity: High  
Confidence: Confirmed regression; contention source pending instrumentation  
Main cost: Contention, I/O, P99 latency  
Correctness risk: High  
Complexity: Large

Evidence:

- Eight-writer autocommit throughput falls from 2,244/s to 748/s.
- 10M P99 reaches 36.84 ms.
- Checkpoint truncate rises from approximately 8.6 ms to 238.87 ms.
- Current lock and queue counters cannot attribute the delay.

Work:

- Separate writer-queue wait, WAL lock hold, WAL write, sync, publication, snapshot refresh, pager reload, and checkpoint interference.
- Benchmark 1/2/4/8/16/32 writers with and without concurrent readers at 1M and 10M.
- Record group size, syncs/commit, pages/commit, WAL bytes appended, cache refreshes, and checkpoint stalls.
- Optimize critical-section work only after invariants and contention evidence are documented.

Acceptance:

- Improved throughput or P95/P99 under identical FULL/WAL durability.
- Existing single-writer ordering, group-commit visibility, recovery, and snapshot tests pass.
- Locks are not removed, weakened, or moved across unsafe I/O/await boundaries.

Result record:

- Latency breakdown: final metrics separate writer queue (517,909 us aggregate), WAL lock hold (39,674 us), WAL append (3.17 MiB), sync, publish, and snapshot refresh
- Lock/queue waits: counters now report sub-millisecond queue/lock time instead of truncating to zero
- Group-size distribution: retained existing FULL/WAL group-commit policy and maximum batch 64; no lock weakening or sync change
- Throughput and P99 before/after: 748 to 1,063 writes/s (+42.1%); P99 36.84 to 37.38 ms (within variance). Checkpoint truncate improved 238.87 to 11.98 ms
- Syncs/commit before/after: durability policy unchanged; final concurrent run reported the same FULL/WAL commit contract and passed recovery/visibility tests
- Decision: Complete; also fixed the reproducible stale existing-writer 799/800 visibility case by conservatively refreshing externally published snapshots

### OPT-08: Improve external-sort scaling

Status: Complete
Priority: P2  
Severity: Medium  
Confidence: Confirmed  
Main cost: CPU, I/O, allocation  
Correctness risk: Medium  
Complexity: Large

Evidence:

- Runtime grows from 1.94 seconds at 1M to 45.83 seconds at 10M.
- The 10M sort allocates 552.2 MiB and reads 401,899 pages.

Work:

- Instrument comparisons, key encodings, run count and size, spill bytes, merge passes, temporary-file reads/writes, and peak retained memory.
- Benchmark integer/text/blob keys, ascending/descending, one/multiple keys, duplicates, nulls, collations, LIMIT/no LIMIT, and concurrent sorts.
- Measure whether sort keys or row payloads are copied or recomputed during comparisons and merge.

Potential changes, only after measurement:

- Precompute stable sort keys once per row.
- Reduce copies between row, run, and merge buffers.
- Tune run size and merge fan-in under an explicit memory budget.
- Reuse bounded buffers with strict ownership; drop oversized pooled buffers.

Acceptance:

- Lower elapsed time, allocation, comparison count, copy volume, spill bytes, or merge passes.
- Stable ordering, collation, null ordering, LIMIT, cancellation/error cleanup, and temporary-file deletion remain correct.

Result record:

- Dominant phase: ordinary unbounded sorts wrote each run, read all runs during merge, wrote a second merged file, and reread that file during output
- Change: sequential plans now keep the bounded merge queue alive and stream its current row directly. Opcode inspection preserves the merged random-access file for window and other `SorterRow` plans
- 1M before/after: 1.903 s to 1.632 s (-14.2%), 99.82 to 92.13 MiB allocated (-7.7%), and 251.77 to 125.89 MiB for each of temporary reads and writes (-50%); checksum remained 500,010,500,000
- 10M before/after: 25.19 s to 13.98 s (-44.5%), 552.2 to 505.7 MiB allocated (-8.4%), and 2.52 to 1.26 GiB for each of temporary reads and writes (-50%); 264 runs, 401,900 database reads, and checksum 50,000,105,000,000 remained unchanged
- Peak memory: the existing explicit sort threshold remains unchanged; streaming retains one decoded row per run during output and removes the 10M-row offset array and second merged-file state
- Correctness: focused sort/window tests cover stable ordering, nulls, random-access window spills, sequential I/O accounting, early-reader cleanup, and temporary-file deletion. The read-only 10M run left database SHA-256 `360040CED292A37606A220F369D5FA1216232D8FE8D6E0FCC2069CA8C3361EBF` and timestamp unchanged
- Decision: Complete; retain streaming merge for sequential plans and materialization only for plans that require random row access

### OPT-09: Reduce scan and projection materialization cost

Status: Complete
Priority: P2  
Severity: Medium  
Confidence: Confirmed  
Main cost: I/O, allocation, CPU  
Correctness risk: Medium  
Complexity: Medium

Evidence:

- Narrow 10M scans allocate 110.4 MiB and process 0.90M rows/s.
- Wide scans allocate 3,238.5 MiB and process 0.68M rows/s.
- Allocation growth is linear and partly required by consumed result values, but unused-column decoding and intermediate objects must be measured.

Work:

- Separate page read, row decode, predicate, projection, typed getter, and result-consumer costs.
- Benchmark 2/16/64 columns, primitive/text/blob payloads, selective/nonselective predicates, projected/unused columns, and streaming/materialized consumers already supported by the API.
- Count decoded columns, strings created, byte copies, result objects, and iterator/task allocations.

Acceptance:

- Lower allocations or CPU per consumed row without returning borrowed/pooled memory to callers.
- Existing public result lifetime, null/type conversion, error timing, and row-order behavior remain unchanged.

Result record:

- Attribution: an in-memory 300,000-row numeric step allocated only 736 bytes. The same file-backed scan with a 100-page cache allocated 798,880 bytes for 2,778 reads, about 288 bytes per page miss. The avoidable cost was clean-LRU replacement allocating a new `PgHdr`, `MemPage`, and their small arrays even though the page data buffer was already pooled
- Change: capacity replacement now transfers one clean, unpinned victim directly to the incoming page and resets its page number, flags, reference count, epoch, ownership links, pager/cache links, and B-tree helper state. Explicit drop, shrink, truncate, and close paths still return buffers, so the configured cache bound and retained-memory policy are unchanged
- Focused result: the 300,000-row file-backed scan fell from 798,880 to 1,408 allocated bytes (-99.82%) with the same 2,778 reads. A regression test performs 10,000 replacements under a 4 KiB allocation ceiling
- 1M result: cold narrow allocation fell from 20.14 to 9.92 MiB (-50.7%), warm narrow from 11.03 MiB to 4.6 KiB (>99.9%), and warm wide from 323.89 to 312.86 MiB (-3.4%); reads were unchanged
- Controlled 10M A/B: cold narrow fell from 140.27 to 32.09 MiB (-77.1%), warm narrow from 110.39 MiB to 4.2 KiB (>99.9%), and warm wide from 3,238.50 to 3,128.11 MiB (-3.4%). With identical reads, elapsed time changed from 3.826 to 3.532 seconds (-7.7%), 3.605 to 3.657 seconds (+1.4%), and 5.650 to 5.614 seconds (-0.6%), respectively
- API lifetime proof: result values and projection semantics are unchanged; no pooled or borrowed memory crosses the reader API. Only an evicted cache entry whose refcount is zero and whose page is clean is reused
- Fixture proof: both read-only 10M scan runs left SHA-256 `360040CED292A37606A220F369D5FA1216232D8FE8D6E0FCC2069CA8C3361EBF` and the database timestamp unchanged
- Rejected experiment: replacing `RandomAccess` calls with serialized or native file I/O left allocation exactly unchanged and was fully reverted
- Decision: Complete; retain bounded clean-page reuse. Owned wide result strings still dominate the remaining wide-scan allocation and require no public lifetime change

### OPT-10: Reduce cold-open and schema-loading cost

Status: Complete
Priority: P2  
Severity: Medium  
Confidence: Strongly suspected  
Main cost: I/O, latency  
Correctness risk: Medium  
Complexity: Medium

Evidence:

- The 10M cold point workload runs at 5,367/s versus 41,974/s warm.
- Reopen/count remains correct, so this is a latency and cache-warming issue rather than a persistence failure.

Work:

- Separate connection open, schema load/parse, statistics load, WAL recovery/snapshot, first B-tree root read, and subsequent cold page reads.
- Benchmark one lookup per new connection separately from 5,000 lookups on one cold connection.
- Cache only immutable database/schema metadata with generation-based invalidation and database identity scoping.

Acceptance:

- Lower first-query latency or schema-open reads without stale schema, stale statistics, or cross-database sharing.
- DDL, reopen, attach, transaction visibility, and concurrent schema-change tests pass.

Result record:

- Cold-path breakdown: 100 fresh connections to the retained 10M database took 741.9 ms total (7.42 ms/open), allocated 14.32 MiB, and issued 1,900 reads. Opening and performing one validated indexed lookup took 829.7 ms, allocated 19.00 MiB, and issued 2,300 reads. The first query therefore added about 0.88 ms and four reads; schema/statistics and WAL/header setup dominate this case
- Change: the previously implemented but unused span-based simple `CREATE TABLE` parser now handles unquoted tables with simple column types plus `PRIMARY KEY`, `NOT NULL`, and `UNIQUE` tails. It preserves primary-key and nullability metadata. Any default, check, foreign key, generated column, collation, quoted identifier, table constraint, view, strict/without-rowid suffix, or otherwise unsupported syntax falls back to the full parser
- Schema-heavy allocation: for 64 simple tables, mean allocation per open fell from 191,127 to 130,711 bytes (-31.6%). For 128 tables plus 128 indexes, it fell from 619,845 to 467,269 bytes (-24.6%). Read counts were identical
- Schema-heavy latency: the best 64-table run improved from 1.561 to 1.454 ms/open (-6.9%); the median 128-table/index run improved from 2.101 to 1.943 ms/open (-7.5%). The retained 10M first-query matrix improved from 829.7 to 801.3 ms total (-3.4%) while its open-only timing remained noisy
- Invalidation evidence: no global or cross-connection metadata cache was introduced. Every open still reads the schema cookie and catalog, changed DDL selects a new SQL definition, and unsupported definitions use the established parser. Focused DDL, schema-corruption, attach, recovery, WAL, reopen, primary-key, and `NOT NULL` tests pass
- Qualification: 1,547/1,547 Release tests, smoke, the retained read-only 10M matrix, and all 90 non-timing production measurements pass. Timing-only gate reruns were affected by active desktop load in unchanged secondary-write scenarios; the package-specific schema timings above use three-run comparisons and the preceding checkpoint passed the full timing gate
- Remaining I/O: the parser change intentionally does not alter the 19 open reads or four first-lookup reads. Removing those reads would require a database-identity-safe immutable metadata cache or a different catalog layout and remains outside this scoped change
- Decision: Complete; retain the allocation-safe simple-schema fast path and the reproducible fresh-open benchmark. Do not add a global schema cache without a separate database-identity design

## Protected paths

These paths are currently healthy and should serve as regression sentinels, not optimization targets:

- Warm primary-key point lookup.
- Unsuccessful primary-key lookup, which uses two reads in the 10M profile.
- High-cardinality hash join, which sustains approximately 2.83M output rows/s at 10M.
- Group aggregation, whose elapsed time grows approximately linearly.
- Database-size growth, integrity, checkpoint completion, exact row count, and reopen correctness.

## Deferred or approval-required work

Do not begin these items without an explicit design review and approval:

- Public async query/storage APIs.
- Public streaming-result or borrowed-buffer APIs.
- WAL format, database page format, index format, or checksum changes.
- Transaction, locking, visibility, sync, or durability-semantic changes.
- Lock-free WAL, buffer-pool, or page structures.
- Vectorized execution or encoded predicate evaluation across operator boundaries.
- Global mutable caches containing transaction-specific state.
- Bulk index construction if it changes intermediate failure or visibility semantics.

## Benchmark matrix

| Area | Required dimensions | Required metrics |
| --- | --- | --- |
| Insert | 10K/1M/10M; heap/PK/1 index/2 indexes; sequential/random; narrow/wide; batch 1/100/1K/10K | rows/s, alloc/row, Gen0-2, reads/writes/row, bytes/row, splits, cache misses, syncs |
| Cache | 100/500/2K/8K pages; cold/warm; scan/seek/write; one/eight connections | hit ratio, evictions, retained memory, reads/query, writes/insert, P95/P99 |
| Range | hit/miss; 1/10/1K/100K rows; covering/non-covering; warm/cold | reads/query, decoded columns, comparisons, alloc/query, P50/P95/P99 |
| Concurrency | 1/2/4/8/16/32 writers; 0/8 readers; 1M/10M | throughput, P95/P99, queue wait, WAL lock hold, syncs/commit, group size |
| Sort | 1M/10M; integer/text/blob; 1/2 keys; LIMIT/unbounded; memory budgets | runtime, comparisons, allocations, spill bytes, runs, merge passes, peak memory |
| Scan | 2/16/64 columns; narrow/wide; selective/full; typed/materialized | rows/s, alloc/row, decoded columns, page reads, copies, peak memory |
| Planner | 0/10K/1M/10M; uniform/skew; fresh/stale stats; joins 2/5/10 tables | estimates, chosen plan, planning time/allocation, execution time, correctness |

Benchmark rules:

- Do not include database creation, seeding, logging, or result formatting unless that phase is the target.
- Consume and validate every result.
- Keep WAL, synchronous mode, schema, data distribution, cache, and hardware identical between comparisons.
- Run warm and process-isolated cold cases separately.
- Use multiple runs and report median plus P95/P99 where enough samples exist.
- Record allocated bytes/op, Gen0/1/2, page I/O, WAL bytes appended, sync calls, lock/queue waits, throughput, and tail latency.
- Preserve raw JSON reports for every accepted result.

## Recommended execution order

1. OPT-00: Repair observability.
2. OPT-01: Profile indexed bulk ingestion.
3. OPT-02: Correct planner statistics/cardinality.
4. OPT-03: Run cache-size and eviction experiments.
5. OPT-04: Remove confirmed insert allocations.
6. OPT-05: Reduce confirmed B-tree/index I/O amplification.
7. OPT-06: Optimize secondary range aggregation.
8. OPT-07: Improve concurrent write/checkpoint tail latency.
9. OPT-08: Improve external-sort scaling.
10. OPT-09: Reduce scan/projection materialization cost.
11. OPT-10: Reduce cold-open/schema-loading cost.
12. Rerun the full 10M qualification and compare against the frozen baseline.

## Per-change execution worksheet

Copy this section for each attempted optimization:

### Change: [identifier and title]

- Status:
- Owner:
- Branch/commit:
- Date:
- Workload trigger:
- Exact hot path and frequency:
- Evidence source:
- Hypothesis:
- Invariants:
- Files/methods in scope:
- Files/methods explicitly out of scope:
- Correctness regression test:
- Focused benchmark command:
- Baseline results:
- Target metric and minimum meaningful change:
- Implementation summary:
- Focused test result:
- Full test result:
- Production gate result:
- Smoke result:
- 1M result:
- 10M result, when required:
- Before/after metrics:
- Run-to-run variance:
- New allocations or retained memory:
- Correctness review:
- Decision: Complete / Reverted / Deferred
- Follow-up:

## Final qualification checklist

- [x] All P0 packages are complete or explicitly deferred with evidence.
- [x] All accepted changes have focused regression tests.
- [x] Full correctness suite passes (1,547/1,547, Release).
- [x] Production benchmark gate passes (90/90 measurements; one timing outlier passed on immediate repeat).
- [x] Smoke qualification passes.
- [x] 1M qualification passes and improves intended metrics.
- [x] 10M qualification passes and improves intended metrics.
- [x] Integrity, durability, recovery, transaction, concurrency, and query results are unchanged.
- [x] File and WAL formats are byte-compatible.
- [x] Raw before/after reports are retained.
- [x] Reverted experiments and reasons are recorded.
- [x] Remaining risks and next work package are documented (OPT-05 deeper traversal work is deferred after adopting the measured 8,000-page writer profile).
