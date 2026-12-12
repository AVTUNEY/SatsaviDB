# Autocommit commit path, 2026-12-12

The allocation and read gates of `tools/production-benchmark-gate.ps1 -SkipTiming` failed on
`integration/plan-wave1` (58d88d7) for `concurrent_autocommit_w2..w16`. This records the baseline,
the attribution to integration merges, the two code changes and the results. No gate threshold changed.

Host: Apple M2 Pro, macOS 27.2, .NET SDK 10.0.201, Release. Other builds and test runs shared the host,
so only allocation and read counts are compared; timing was skipped.

## Method

Concurrent-only runs use the gate's own parameters (`--rows 2000 --runs 7 --storage file --journal wal
--no-sqlite --instrument-vfs`, iterations `ceil(256 / writers)`, warmup `max(4, ceil(128 / writers))`),
one process per writer count, seven-run medians of `allocated_bytes / rows` and `vfs_read_calls / rows`.
Allocation stacks came from `dotnet-trace collect --profile gc-verbose` on a two-writer console loop
(prepared `INSERT ... VALUES (?1, ?2, ?3)`, 30,000 commits) for 9b42b06 and 58d88d7, aggregated by
allocating stack. Neither the tool nor the console loop is part of the repository.

Limits with `-SkipTiming` (x1.10): allocation w2/w4 1430, w8 1485, w16 1925, w32 2530 B/commit;
reads w2..w8 3.25, w16 5.0, w32 8.0 per commit.

## Baseline (main, 9b42b06) and integration tip (58d88d7)

| Writers | 9b42b06 B/commit | 9b42b06 reads | 58d88d7 B/commit | 58d88d7 reads |
| --- | ---: | ---: | ---: | ---: |
| 1 | 453 | 0.00 | 453 | 0.00 |
| 2 | 1224 | 2.50 | 1459 | 3.00 |
| 4 | 1255 | 2.53 | 1585 | 3.28 |
| 8 | 1331 | 2.54 | 1712 | 3.41 |
| 16 | 1494 | 2.54 | 1985 | 3.47 |
| 32 | 1988 | 2.53 | 2278 | 3.50 |

9b42b06 passes the whole gate on this host (`Production benchmark gate passed for 126 measurements.`).
The single-writer case did not change: the cost is paid only when another connection committed since
the writer's last statement.

## Attribution

Concurrent runs at every first-parent merge between 9b42b06 and 58d88d7 (medians, w2 / w4 / w8):

| Merge | B/commit | reads/commit | Change |
| --- | --- | --- | --- |
| adbb8d9 storage integrity, b355ee1 tooling, 53327cc execution state | 1224 / 1255 / 1331 | 2.50 / 2.53 / 2.54 | none |
| ea320ec schema persistence | 1440 / 1559 / 1676 | 3.00 / 3.28 / 3.41 | +216..345 B, +0.50..0.87 reads |
| 0a4b161 .. 65a7113, 0db166b, eb845ff | 1439 / 1558 / 1677 | 3.00 / 3.28 / 3.41 | none |
| 28427f0 storage concurrency (ADR-0012, ADR-0013) | does not build; 0db166b right after is unchanged | | none |
| 6f42543 coordination and cleanup | 1459 / 1585 / 1710 | 3.00 / 3.28 / 3.41 | +20..35 B |
| 4798438 DML (ADR-0018), 1d1b5fa planner, 8f7ac79 SQL follow-up | 1460 / 1585 / 1711 | 3.00 / 3.28 / 3.41 | none |

Cost centers, from the allocation stacks and the code:

- **ea320ec** added `ReloadSchemaIfCookieChanged` to `SatsaviConnection.ReloadStorageForWriter`
  (a writer must compile against another connection's DDL). With more than one connection the begin
  is never cache-safe (`DatabaseEnvironment.Attach` requires `_references == 1`), so `BTree.BeginTrans`
  runs `RefreshReadSnapshot(forceCacheReload: true)` and drops page 1 again. Page 1 was therefore read
  twice per commit, and allocated a second `PgHdr`, `MemPage` and its arrays: the +0.5 reads at w2
  (more at w4/w8, where fewer commits follow their own). The same merge added `MarkFtsIndexesStale` to
  `RebaseLogicalStorageState`, which enumerated `Schema.AllTables()` through a boxed enumerator.
- **6f42543** takes SHARED and the WAL reader slot at statement start (`AcquireStatementReadLock`),
  releasing an idle reader first, so `Pager.ObtainLock` allocated its `Stopwatch` on every statement.
- Present before the integration and on the same path: the `Action<PgHdr>` built by
  `bt.Page1?.DbPage?.Let(bt.Pager.Unref)` on every cache refresh, and the boxed `List<uint>`
  enumerators in `Pager.TryInvalidateIncrementalWalPages`.
- Not involved: ADR-0018 statement savepoints (an autocommit statement that starts the transaction
  opens none), ADR-0012 header comparison (WAL mode skips it), ADR-0013 writer release (the WAL FULL
  path already released the role mid-commit), command pooling (the benchmark reuses one prepared
  command per writer) and parameter binding by name (stack-allocated slot map, no samples).

## Changes

1. `Remove per-statement allocations from the writer refresh path`: `Pager.ObtainLock` measures lock
   waits with `Stopwatch.GetTimestamp`; `BTree.ReleasePage1` replaces the `Let` delegate;
   `TryInvalidateIncrementalWalPages` iterates by index; `DatabaseSchema.MarkFtsTablesStale` iterates
   the dictionary's struct enumerator.
2. `Refresh the WAL writer cache once at the writer gate`: for an autocommit WAL writer whose begin is
   not cache-safe and that has no open transaction, `BTree.RefreshWriterCacheBeforeBegin` runs the
   full refresh that `BeginTrans` would run, before the schema cookie check, and marks the begin
   cache-safe. Page 1 is then read once and reused. Why this is equivalent and when the mark is
   cleared: [../modules/storage/concurrency-and-locking.md](../modules/storage/concurrency-and-locking.md)
   (writer admission, step 5). Explicit transactions, rollback modes and connections with an open read
   transaction keep the refresh in `BeginTrans`.
3. `Validate stored rows and integrity in the concurrent autocommit benchmark`: the scenario reported
   `-1` as validation; it now reopens the file, requires `writers * (warmup + iterations)` rows and
   `PRAGMA integrity_check = ok`, and reports count and checksum for the gate's consistency check.

## Results

Concurrent-only runs (medians; seven runs):

| Writers | 58d88d7 | Change 1 only | Changes 1 + 2 | Limit B | reads 58d88d7 / 1 / 1+2 | Limit reads |
| --- | ---: | ---: | ---: | ---: | --- | ---: |
| 1 | 453 | 414 | 413 | 715 | 0.00 / 0.00 / 0.00 | 2.5 |
| 2 | 1459 | 1225 | 1080 | 1430 | 3.00 / 3.00 / 2.50 | 3.25 |
| 4 | 1585 | 1309 | 1091 | 1430 | 3.28 / 3.28 / 2.53 | 3.25 |
| 8 | 1712 | 1410 | 1157 | 1485 | 3.41 / 3.41 / 2.54 | 3.25 |
| 16 | 1985 | 1580 | 1368 | 1925 | 3.47 / 3.47 / 2.54 | 5.0 |
| 32 | 2278 | 2166 | 1853 | 2530 | 3.50 / 3.50 / 2.53 | 8.0 |

Run-to-run spread within one writer count stayed under 60 B except for single outlier runs (up to
+300 B at w16/w32, the gate takes the median). Change 1 alone does not pass the read limit; change 2
removes the extra page 1 read.

Full gate, same session, `pwsh tools/production-benchmark-gate.ps1 -SkipTiming`:

| Scenario | 58d88d7 B/commit, reads | Final B/commit, reads |
| --- | --- | --- |
| concurrent_autocommit_w1 | 453, 0.00 | 414, 0.00 |
| concurrent_autocommit_w2 | 1460, 3.00 | 1097, 2.50 |
| concurrent_autocommit_w4 | 1586, 3.28 | 1094, 2.53 |
| concurrent_autocommit_w8 | 1755, 3.41 | 1202, 2.54 |
| concurrent_autocommit_w16 | 2005, 3.47 | 1333, 2.54 |
| concurrent_autocommit_w32 | 2390, 3.49 | 1813, 2.53 |

58d88d7 failed six checks (w2/w4/w8/w16 allocation, w4/w8 reads); the final build printed
`Production benchmark gate passed for 126 measurements (timing skipped).` Syncs per commit (w4 0.254,
w8 0.160), full-sync and WAL-write checks were unchanged. Every query scenario (indexed point,
batched commit, checkpoint, sorts, JSON, FTS, set operations, group by, secondary-index DML) had the
same allocation and read medians before and after, within 80 bytes.

Unit evidence:

- `Concurrency/WalWriterCacheRefreshTests.AlternatingAutocommitWriters_ReadEachChangedPageOncePerStatement`:
  40 alternating single-page inserts on two WAL connections read 120 times without change 2 and at
  most 80 with it (assertion: `<= 2` per insert). The other two tests in the class check visibility of
  rows and remote DDL across alternating writers, and that statements after a write that failed to
  compile under the gate (another writer's splits, `REINDEX`, an insert) stay current. Clearing the mark
  when the lease ends (`EndWriterTurn`) is defensive: every public write passes `Attach` or a read
  `BeginTrans` first, both of which reset it, so no test can observe a mark left behind.
- `Performance/ApiAllocationBaselineTests`, new entry `alternating_wal_autocommit` (two connections,
  WAL NORMAL, B per insert): 1218 on 58d88d7, 1050 with change 1, 762 with both; limit 900.

## Correctness runs on the final build

- `dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release --no-build`:
  `Passed!  - Failed:     0, Passed:  2992, Skipped:     0, Total:  2992`.
- `pwsh tools/durability-gate.ps1`: 116 passed, `Durability fault-injection gate passed.`
- `pwsh tools/hardening-campaign.ps1 -Seeds 2 -DifferentialIterations 2000 -SemanticIterations 2000
  -TransactionSteps 2000 -NoBuild`: `Hardening campaign passed: 4000 mutation/query differential
  iterations, 4000 semantic differential iterations, and 4000 transaction-model steps.`
- `scripts/check-comments.sh` and `scripts/check-doc-sizes.sh` pass.

## Findings outside this change

- A connection's `PRAGMA page_count` and `PRAGMA integrity_check` use a stale page count after another
  connection's WAL commits grew the file: first connection inserts one row, second inserts 30 rows of
  600 bytes (root split, 7 pages), then the first reports `page_count = 2` and
  `Interior page 2 has invalid right child 7`. A fresh connection reports `ok`; row counts and the
  file are correct, and a write by the stale connection allocates correctly. Present from ea320ec
  (before it the second connection's rows were not visible at all). The new tests check integrity on
  a fresh connection for this reason.
- `SatsaviCommand.Prepare` on a connection that has not run a statement since another connection's
  `CREATE TABLE` fails with `no such table`; SQLite re-reads the schema and retries the prepare.
