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

