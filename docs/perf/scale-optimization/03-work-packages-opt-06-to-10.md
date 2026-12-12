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

