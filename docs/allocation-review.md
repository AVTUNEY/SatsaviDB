# Runtime allocation review

Date: 2026-07-16  
Scope: executor, record codec, result reader, B-tree/page cache, pager, WAL,
transactions, lock/group-commit coordination, JSON/table functions, and the
existing SQL benchmark harness.

Correctness, durability, crash recovery, transaction semantics, and buffer
ownership were treated as hard constraints. Changes were accepted only when
both the focused BenchmarkDotNet benchmark and a database-level benchmark did
not regress execution time.

## Accepted finding 1: concatenation allocated and lost temporary ownership

### Finding

`VdbeExecutor.ConcatOp` created an exact `byte[]` for every SQL `||` operation.
It also stringified numeric operands on copied `Mem` values. Those conversions
rented buffers, but the copied owners were discarded without calling
`Release()`. This was a per-expression, per-row hot-path issue.

### Current allocation behavior

Before the change:

- one exact result `byte[]` per concatenation;
- up to one pooled UTF-8 rental per non-text operand, with the rental not
  returned by this method;
- one caller-owned result `string` when the reader materializes the value.

After the change:

- the destination register rents once and reuses its capacity across rows;
- conversion temporaries are released in `finally`;
- a scratch rental occurs only if the destination aliases an input;
- the caller-owned result `string` remains.

### Recommended change implemented

The method now writes into `Mem.PrepareBlobWrite`, marks that buffer as text,
and reuses it on later rows. Aliasing uses an `ArrayPool<byte>` scratch buffer.
Temporary numeric conversions have explicit ownership flags and are released
in all exit paths.

### Correctness and ownership analysis

- `res` owns the reusable result buffer until the register is released.
- Copied numeric operands own only the temporary buffers produced by
  `Stringify`; this method releases those buffers.
- Existing text/blob operands remain owned by their source registers and are
  never released here.
- Alias scratch is method-local and always returned in `finally`.
- No span or pooled buffer crosses an async boundary or escapes to a caller.
- `checked` length addition preserves failure on oversized concatenations.
- The method is statement-local; no buffer is concurrently accessed.

### Trade-offs

- Query latency improves slightly and throughput increases in the SQL test.
- Managed allocation drops substantially.
- The alias branch adds modest code complexity but makes lifetime rules
  explicit and avoids use-after-return.
- The public API is unchanged.

### Benchmark

`ConcatBenchmarks`, with `[MemoryDiagnoser]` and `[ThreadingDiagnoser]`, measured
text-plus-integer concatenation on .NET 10 / Apple M2 Pro:

| Method | Mean | Allocated/op | Gen0/1,000 ops |
|---|---:|---:|---:|
| Original | 25.65 ns | 88 B | 0.0105 |
| Optimized | 25.30 ns | 0 B | 0 |

The realistic 999-row SQL query `SELECT name || ':' || category ...` dropped
from 4,879,024 B to 1,308,544 B over 30 executions (73.2%). Steady-state mean
fell from approximately 0.84-0.88 ms to 0.77-0.79 ms per execution. The
remaining bytes predominantly belong to result strings returned to the caller.

## Accepted finding 2: UTF-8 cache allocated nodes and was collision-unsafe

### Finding

`Utf8ConversionCache` used a `Dictionary` plus `LinkedList`. Each admitted
value allocated a key copy and linked-list node, and one-off values were
retained. More importantly, `TryGetValue` trusted a 32-bit hash without
comparing bytes, so a collision could return incorrect text.

### Current allocation behavior

Before the change:

- cache object, dictionary, linked list, and lock per statement that used it;
- decoded `string`, copied key `byte[]`, and `LinkedListNode` per distinct
  admitted value;
- dictionary growth storage as capacity increased.

After the change:

- two small fixed metadata arrays and one fixed entry array per cache;
- a decoded `string` per miss, which is required by the current consumers;
- a key copy only after the value is observed twice;
- no dictionary growth or linked-list node allocations.

### Recommended change implemented

The cache is now bounded and direct-mapped, validates hash, length, and bytes,
and uses a two-hit admission filter. Capacity remains clamped from 8 through
128, preserving the prior public behavior; power-of-two capacities use a mask.

### Correctness and ownership analysis

- The cache owns admitted key copies and strings until `Clear` or statement
  frame release.
- It never stores caller buffers, so later register reuse cannot mutate keys.
- A lock is retained because the class is public and was previously safe for
  concurrent calls, even though engine usage is statement-scoped.
- Hash collisions can reduce hit rate but cannot return the wrong string.
- No pooled memory or async lifetime is involved.

### Trade-offs

- Direct mapping is simpler and bounded but can evict unrelated values that
  share a slot.
- One-off scans retain less memory and execute faster.
- A value used exactly twice is decoded twice; repeated low-cardinality values
  are cached from the second observation onward.
- Public API and concurrency behavior are preserved.

### Benchmark

`Utf8ConversionCacheBenchmarks` uses `[MemoryDiagnoser]` and
`[ThreadingDiagnoser]`:

| Workload | Method | Mean | Allocated/op | Gen0/1,000 ops |
|---|---|---:|---:|---:|
| Unique | Original | 58.55 ns | 156 B | 0.0186 |
| Unique | Optimized | 26.31 ns | 60 B | 0.0071 |
| Repeated | Original | 35.45 ns | 5 B | 0.0005 |
| Repeated | Optimized | 9.73 ns | 5 B | 0.0006 |

Database-level allocation reductions were modest: about 65 B per grouped or
string-function execution and 147 B per `json_each` execution, with no
consistent latency regression.

## Reviewed hot paths where allocations should remain

### Record creation and decoding

`ExecuteMakeRecord`, `ExecutePatchRecord`, `SerializeMemRowOwned`, and
`PersistentIndexStore` use bounded `stackalloc` for common column counts and
`ArrayPool<T>` for larger scratch. Serialized rows that outlive the call own
their storage. Text returned through the reader must be a stable `string`, and
blob results must be copied before caller ownership. Pooling either without a
public lifetime object would create use-after-return risks.

Very wide ephemeral rows still allocate a temporary `uint[]`. This is not a
measured common path and should not be changed until a 64+ column workload
shows pressure.

### Page cache and B-tree traversal

`PgHdr` is allocated per cache miss; its page data is pooled. A page object must
remain stable while pinned and while referenced by B-tree cursors. Eviction
detaches the `MemPage` helper before returning page bytes, preventing stale
references to pooled data. B-tree split code allocates owned cell copies and
lists because cells survive page rewrites. Pooling those objects without a
transaction-scoped owner would increase corruption risk.

The rare B-tree cell-build alias fallback intentionally uses a new array after
an `ArrayPool` rental aliases input storage. This defensive allocation should
remain.

### Pager, WAL, and recovery

WAL batch writes reuse `_batchWriteBuffer`; checkpoint and frame recovery page
buffers are returned in `finally`. Pager journal scratch is reused. WAL recovery
creates dictionaries/lists once per open/recovery to reconstruct the last
committed frame map. These are not per-page steady-state allocations and are
preferable to shared mutable recovery state.

Rollback-journal recovery currently creates one record buffer per recovery,
not per record. Converting it to a pool would have negligible steady-state
benefit and add an exception-path ownership obligation.

### Transactions and locks

`TransactionContext` and its undo list are per explicit transaction. Undo
entries reference index keys that must remain valid through rollback. They
cannot borrow executor scratch. Group commit allocates one `Batch` per physical
durability batch; participants share it. This is low frequency relative to row
execution and makes completion/exception ownership clear.

Expected contention is handled with monitors, semaphores, and result codes;
exceptions are not used as the ordinary lock-wait path.

### Result materialization

Typed getters for integers and doubles are allocation-free. `GetString` must
create a stable managed string for uncached text, and `GetBlob` must return an
owned copy. `Rows()` intentionally allocates a dictionary and boxes numeric
values per row; it is a convenience materializer, not the low-allocation API.
Performance-sensitive callers should use `Read()` and typed getters.

### JSON, FTS, and table functions

`json_each` parses a `JsonDocument` and materializes ephemeral rows. Those
allocations dominate its current benchmark, but replacing them safely requires
a streaming table-function cursor with explicit document/input lifetime. FTS
token arrays and postings results likewise have query-scoped ownership.
Neither should be converted to pooled memory piecemeal.

## Prioritized report

### 1. Critical allocation issues in hot paths

- Fixed: per-row concatenation result arrays and unreleased numeric conversion
  rentals.
- Fixed: collision-unsafe UTF-8 cache lookup, which was a correctness issue in
  addition to allocation overhead.
- No unresolved allocation issue found that currently threatens durability,
  recovery, transaction correctness, or page-buffer ownership.

### 2. High-impact improvements

- Design a streaming `json_each`/`json_tree` cursor so rows are produced on
  demand without an ephemeral row list. Benchmark empty, single, small, and
  large arrays before implementation.
- Add a caller-owned/streaming result API only if application benchmarks show
  `Rows()` dictionary materialization is common. Preserve the current API.
- Profile compound queries and hash joins for row-key string construction;
  move to structural fingerprints only after collision/equality tests prove
  exact semantics.

### 3. Medium-impact improvements

- Benchmark wide (64+ column) ephemeral record serialization before replacing
  its temporary array with exception-safe pooled scratch.
- Benchmark high-cardinality FTS ingestion and querying before changing token
  ownership or iterator state machines.
- Consider presizing transaction undo storage only when a bulk DML row estimate
  is reliable; over-allocation would worsen small transactions.

### 4. Low-value micro-optimizations

- Startup/schema LINQ in registry and metadata code.
- Diagnostic snapshot `ToArray`/`ToList` calls.
- One-time WAL recovery dictionaries and lists.
- Pager recovery's single record buffer.
- Reflection and opcode metadata initialization, which occur outside execution.

### 5. Allocations that should intentionally remain

- Stable strings and blobs returned to callers.
- Page header/cursor objects whose identity survives a method call.
- Owned B-tree split cells and index keys.
- Transaction undo entries.
- Recovery maps and diagnostic snapshots.
- Exceptions for corruption, misuse, and I/O failure.

### 6. Benchmarks that must be added

- BDN database fixtures for empty, one-row, 100-row, and 10,000-row typed and
  materialized reads.
- Cache-hit/cache-miss B-tree traversal with pages read and bytes copied.
- WAL commit/checkpoint/recovery with allocated bytes, writes, syncs, p95, and
  p99.
- Concurrent readers and mixed readers/writers with lock contention and p99.
- Streaming-versus-materialized JSON table functions.
- Wide-row record encode/decode and large-blob LOH boundaries.

The existing SQL harness already reports mean, p95, p99, rows/s, allocation,
GC collections, VFS calls, bytes, and file-size growth. BDN should remain the
focused microbenchmark layer; the SQL harness is the integration/latency layer.

### 7. Risks introduced by accepted changes

- Direct-mapped UTF-8 entries may have lower hit rates under adversarial slot
  collisions; correctness is protected by full byte comparison.
- The admission filter decodes the second occurrence again. Benchmarks show
  repeated workloads are still faster.
- Concatenation alias handling depends on the scratch `finally`; regression
  tests must retain cases where output aliases either operand.
- Reused destination buffers may retain capacity until statement disposal.
  This lowers churn but can retain the largest concatenation for that register;
  large-record/LOH tests should monitor this behavior.

## Reproduction

Focused BDN runs:

```bash
dotnet run --project SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj \
  -c Release -- --benchmarkdotnet \
  --filter '*Utf8ConversionCache*' --job short

dotnet run --project SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj \
  -c Release -- --benchmarkdotnet \
  --filter '*ConcatBenchmarks*' --job short
```

Integration allocation run:

```bash
dotnet run --project SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj \
  -c Release -- --scenario string_concat,json_each,group_by,string_function \
  --rows 10000 --iterations 30 --warmup 5 --runs 5 --no-sqlite
```
