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
