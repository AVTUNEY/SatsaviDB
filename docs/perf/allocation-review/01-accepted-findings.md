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

