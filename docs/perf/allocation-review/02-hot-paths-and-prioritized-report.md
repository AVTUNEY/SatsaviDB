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
