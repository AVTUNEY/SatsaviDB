# Infrastructure

**Purpose.** Shared helpers below the compiler and executor: object and array
pools, caches, text codecs, hashing, randomness, SIMD helpers, mutex
wrappers, statistics records and the execution memory budget. Most types are
small and many are process-wide statics, so the main risk is hidden sharing
between connections and databases.

**Folder / namespace.** `src/SatsaviDB/Infrastructure/` with sub-folders
`Caching`, `Codecs`, `Common`, `Memory`, `Pooling`, `Simd`, `Statistics`,
`Threading`. Namespaces are mixed: `SatsaviDB.Infrastructure`,
`SatsaviDB.Infrastructure.Caching`, `SatsaviDB.Infrastructure.Memory`,
`SatsaviDB.Infrastructure.Common`, `SatsaviDB.Infrastructure.Threading`,
`SatsaviDB.Infrastructure.Statistics`.

**Depends on / used by.** Used mainly by `Execution`, `Compiler`,
`Functions` and `Api`; storage uses `SatsaviMutex`/`MutexFactory`
(`VfsRegistry`, `MemoryVfs`) and `SatsaviRandom` (`DefaultVfs.Randomness`).
Statement reuse (`StatementPool`, per-connection plan cache) is documented in
detail by the execution/API docs; it is summarised here only.

## Invariants

- **Pools reset on return, not on rent.** `ObjectPool<T>.Return` calls
  `IPoolable.Reset`; `AggSlotArrayPool.Return` clears the array;
  `RowSetPool.Return` clears the set; `PooledRowidListPool`/`PooledRowidSetPool`
  call `ResetForPool`; `StatementPool.Return` calls
  `SatsaviStatement.PrepareForPoolStorage`. Public API objects (commands,
  readers, parameters) are never pooled (ADR-0010). A rented object therefore never carries data
  from a previous owner unless its reset method is incomplete.
- **Pools are bounded.** Every static pool caps its retained count (listed
  below); large fingerprint workspaces also trim capacity on reset
  (`EphemeralRowFingerprintSet.Reset`, `EphemeralRowFingerprintIndex.Reset`,
  `EphemeralRowFingerprintList.Reset`).
- **Execution memory is accounted per connection and per process.**
  `ExecutionMemoryBudget.Reserve` adds to connection, query and the static
  `s_globalBytes`, and rolls all three back before throwing `NoMem` when any
  limit (`SatsaviResourceLimits`, `GlobalConfig.Instance.MemoryLimit`) is
  exceeded. `BeginQuery` throws if the previous operation leaked
  reservations. The connection allows one top-level operation at a time, so
  query usage is reset at that boundary while connection usage is released
  by each operator that reserved it. Operators release their reservations
  during statement reset; `EndQuery` still zeroes the query counter so an
  error cannot poison the next operation, and the connection counter keeps
  exposing ownership leaks.
- **Fingerprint workspaces are sized for the common case.** Dictionary and
  `HashSet` capacities are prime-rounded, so 100k entries need about 156k
  slots; the 200,000-slot retention limit (`EphemeralRowFingerprintIndex.MaximumRetainedCapacity`,
  `EphemeralRowFingerprintSet`) keeps that workspace and trims larger ones.
  The pools hold 2 because a compound query can need two workspaces at once;
  keeping them that small bounds retained memory after unusually large results.
- **`PooledRowidSet` stores one-based indexes** into its contiguous rowid
  buffer, so every `long` rowid (including 0) is representable without a
  separate occupancy array.

## Pools

| Pool | File | Owner / lifetime | Key / shape | Cap | Reset / invalidation | Thread-safety |
|------|------|------------------|-------------|-----|----------------------|---------------|
| `StatementPool` | `Memory/StatementPool.cs` | Static, process | One `[ThreadStatic]` slot + shared stack of `SatsaviStatement` | 32 (+1 per thread) | `PrepareForPoolStorage` on return, `Rebind(vdbe)` on rent; `Clear()` disposes | Stack under lock; thread slot unsynchronised by design |
| `ObjectPool<T>` | `Memory/ObjectPool.cs` | Instance owned by each static wrapper below | `ConcurrentBag<T>` | ctor arg | `IPoolable.Reset` on return | Lock-free (`ConcurrentBag` + CAS count) |
| `EphemeralSetPool` | `Memory/EphemeralSetPool.cs` | Static | `HashSet<string>` | 512 | `Clear` | via `ObjectPool` |
| `EphemeralRowFingerprintSetPool` | `Memory/EphemeralRowFingerprintSetPool.cs` | Static | `HashSet<RowFingerprint>` | 2 | Clear, trim if > 200,000 slots | via `ObjectPool` |
| `EphemeralRowFingerprintIndexPool`, `EphemeralRowFingerprintListPool` | `Memory/EphemeralRowFingerprintIndexPool.cs` | Static | `Dictionary<RowFingerprint,int>`, `List<RowFingerprint>` | 2 each | Clear, trim above 200,000 / 131,072 | via `ObjectPool` |
| `EphemeralRecordArenaPool` | `Memory/EphemeralRecordArena.cs` | Static | `EphemeralRecordArena` | 16 | Releases budget reservation, trims capacity | via `ObjectPool` |
| `AggSlotArrayPool` | `Caching/AggSlotArrayPool.cs` | Static | Buckets by length 4/8/16/32/64 | 16 per bucket | `Array.Clear` on return; other lengths dropped | One lock per bucket |
| `RowSetPool` | `Memory/RowSetPool.cs` | Static | `SortedSet<long>` | 16 | `Clear` | Lock |
| `PooledRowidListPool`, `PooledRowidSetPool` | `Memory/PooledRowidList.cs` | Static | Rowid list / open-addressing set backed by `ArrayPool<long>` | 32 each | `ResetForPool`; `ReleaseBuffer(s)` when the pool is full | Lock |
| `MemArrayPool`, `Utf8BufferPool`, `SortComparisonBufferPool` | `Memory/*.cs` | Thin wrappers over `ArrayPool<T>.Shared` | `Mem[]`, `byte[]`, `bool[]`/`int[]` | ArrayPool policy | `MemArrayPool.Return` clears by default; others optional | `ArrayPool.Shared` is thread-safe |
| `BtCursorPool` (storage) | `Storage/BTree/BTreeTypes.cs` | Instance owned by execution objects | `BtCursor` | 64 | Field-by-field reset | None |

## Caches

| Cache | File | Owner / lifetime | Key | Capacity / eviction | Invalidation | Thread-safety |
|-------|------|------------------|-----|---------------------|--------------|---------------|
| `QueryPlanCache` (per connection) | `Caching/QueryPlanCache.cs` | `SatsaviConnection._queryPlanCache` | Schema key, statistics version, LIKE mode and the SQL text as written (no normalization: names keep the statement's spelling and whitespace) | 256, LRU (the dictionary grows on demand: presizing it to 256 cost about 8 KB on every connection open, `ApiAllocationBaselineTests` `connection_open_close`) | `ClearQueryPlanCache` on schema change and by `SatsaviResourceLimits` callback | Lock, plus a lock-free hit path for the owning connection (`TryRecordHitForActiveConnection`: `SatsaviConnection` rejects overlapping operations, so it updates its own LRU without the lock used by diagnostic and direct cache access) |
| `PatternMatchCache` | `Memory/PatternMatchCache.cs` | Static, process | (pattern, text, LIKE/GLOB; `CacheKey.Type` 0 = LIKE, 1 = GLOB) | 256, oldest-access eviction | `Clear()` only | Lock; used by `BuiltinFunctions.GlobMatch` and default-case `LikeMatch` without ESCAPE |
| `Utf8ConversionCache` | `Caching/Utf8ConversionCache.cs` | `ExecutionFrame.Utf8Cache` (one per executor frame, capacity 128) | UTF-8 bytes (hash + full compare) | Direct-mapped (allocation-free lookup); admitted on second sighting so values seen once in a scan are not retained | `ExecutionFrame` reset clears it | Lock |
| `CollationCache` | `Caching/CollationCache.cs` | Static, process | Collation name | Unbounded intern table | `Clear()` | Lock |
| `StringInterningPool` | `Caching/StringInterningPool.cs` | `SatsaviConnection._stringPool` is **static**: one pool for every connection | String | 256 via `Intern`, 512 via `PreloadSchemaNames` | Never cleared by the engine | Lock |
| `KeyInfoCache` (storage) | `Storage/Indexes/PersistentIndexStore.cs` | Static `ConditionalWeakTable` | `IndexInfo` instance | GC-driven | Collection of the `IndexInfo` | Thread-safe |

## Other helpers

| Type | File | State |
|------|------|-------|
| `ExecutionMemoryBudget` | `Memory/ExecutionMemoryBudget.cs` | One per connection (`SatsaviConnection.Lifecycle.cs`); static `s_globalBytes` shared by all connections |
| `SatsaviRandom` | `Common/SatsaviRandom.cs` | Static singleton, lazily seeded, `lock` around generation |
| `SatsaviHash` | `Common/SatsaviHash.cs` | Instance hash table (`Api/Types/CoreTypes.cs`) |
| `SatsaviUtil` | `Common/SatsaviUtil.cs` | Static immutable lookup table `UpperToLower` |
| `SqlIdentifier`, `SqlIdentifierComparer` | `Common/SqlIdentifier.cs` | Stateless; SQLite's identifier rule (fold `A`-`Z` only, other characters exact). `Comparer` is one shared immutable instance; hashes use `OrdinalIgnoreCase` for ASCII text and a stack-folded copy otherwise (ADR-0029) |
| `SorterComparer` | `Common/SorterComparer.cs` | Interns collation names through `CollationCache` |
| `Utf8Codec` | `Codecs/Utf8Codec.cs` | Static immutable `Encoding` instances |
| `SimdComparisons` | `Simd/SimdComparisons.cs` | Stateless; no callers in `src` since the unused `BatchOperations` was removed (covered by `SimdComparisonTests`) |
| `SatsaviMutex`, `MutexFactory` | `Threading/SatsaviMutex.cs` | Static `_isMultiThreaded`, set by `GlobalConfig` (`ThreadSafe > 0`); mutexes created while it is false are permanent `NoMutex` instances |
| `TableStatistics`, `ColumnStatistics` | `Statistics/TableStatistics.cs` | Plain records; the live copy used by planning is `TableInfo.Statistics` |

## Process-wide state and cross-database sharing

- No cache in this folder holds query results or rows. The process-wide result
  caches (`QueryResultCache`, `ResultSetCache`) and the global plan cache were
  removed as dead code (ADR-0010); a new one would need a database identity
  in its key.
- `ArrayPool<byte>.Shared` (not owned here, but used by the pager, the record
  codec and every `Dyn` Mem) hands buffers to any connection with their old
  contents. Consumers must never read bytes they did not write: the pager
  zeroes page buffers in `PCache.Fetch` (PLAN W1.1, a new `:memory:` database
  read a closed file database's catalog), and a Mem writes only into buffers it
  owns (`Mem.PrepareOwnedBuffer`, see `docs/modules/execution/memory-and-records.md`).
- `PatternMatchCache` retains up to 256 (pattern, row text) pairs from any
  database in the process until evicted. Results are pure, so this is a data
  retention concern, not a correctness one.
- `StringInterningPool` (static on `SatsaviConnection`) and `CollationCache`
  intern identifiers from every database opened in the process; bounded
  (pool) or unbounded (collations).
- `[ThreadStatic]` slots: `StatementPool._threadStatement` and (storage)
  `VfsErrorState.t_lastError`. A pooled statement parked in a
  thread slot is released only when that thread rents again or calls `Clear`.

## Tests

`tests/SatsaviDB.Tests/Performance/ApiAllocationBaselineTests.cs`,
`ConcatAllocationTests.cs`, `SorterAndPatternPerformanceTests.cs`,
`ConfirmedPerformanceRegressionTests.cs`; allocation gates in
`tools/production-benchmark-gate.ps1`. See also `docs/perf/allocation-review/`.

## How to change it

- A new pool must reset on return and cap both item count and retained
  capacity; prefer `ObjectPool<T>` with an `IPoolable.Reset`.
- A new process-wide cache must state its key; include the database path (or
  connection) if values depend on data or schema, and wire invalidation into
  `SatsaviConnection.SchemaCoordination` and `SatsaviCommand`.
- Gate: performance tests above and `tools/production-benchmark-gate.ps1`.

## Removed dead code

ADR-0010 removed, after checking for references in `src/`, `tests/`,
`benchmarks/`, `tools/` and `samples/`: `QueryResultCache`, `ResultSetCache`,
`GlobalConfig.QueryPlanCache`, `StatisticsRegistry` (write-only),
`StatementCache`, `MemValuePool`, `SatsaviParameterPool`, `UnmanagedPageCache`,
`UnmanagedMemoryPool`, `HybridPageCache`, `TableAnalyzer`, `ComparerCache`,
`ByteArrayPoolHelper`, `ColumnStatistics`, `SqlNormalizer.NormalizeWithParams`
(the rest of `SqlNormalizer` went with W1b.8, when the plan cache started keying on the SQL as written)
and `SatsaviCommandPool`. `TableStatistics` keeps only `TableName`/`RowCount`
(the live copy is `TableInfo.Statistics`).
