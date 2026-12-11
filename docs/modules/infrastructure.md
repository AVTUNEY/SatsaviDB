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
  `SatsaviStatement.PrepareForPoolStorage`; `SatsaviCommandPool.ReturnInternal`
  calls `PrepareForPoolStorage`. A rented object therefore never carries data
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
  reservations.

## Pools

| Pool | File | Owner / lifetime | Key / shape | Cap | Reset / invalidation | Thread-safety |
|------|------|------------------|-------------|-----|----------------------|---------------|
| `StatementPool` | `Memory/StatementPool.cs` | Static, process | One `[ThreadStatic]` slot + shared stack of `SatsaviStatement` | 32 (+1 per thread) | `PrepareForPoolStorage` on return, `Rebind(vdbe)` on rent; `Clear()` disposes | Stack under lock; thread slot unsynchronised by design |
| `SatsaviCommandPool` | `Pooling/SatsaviCommandPool.cs` | Static singleton `_instance`, process; pre-creates 16 commands | `[ThreadStatic]` slot + stack | 32 | `PrepareForPoolStorage` on return, `ResetForReuse` on rent | Stack locked; used by `SatsaviConnection.Transactions.cs` and `SatsaviCommand` |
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
| `QueryPlanCache` (per connection) | `Caching/QueryPlanCache.cs` | `SatsaviConnection._queryPlanCache` | Normalized SQL | 256, LRU | `ClearQueryPlanCache` on schema change and by `SatsaviResourceLimits` callback | Lock, plus a lock-free hit path for the owning connection |
| `GlobalConfig.Instance.QueryPlanCache` | same | Process | Normalized SQL | 256 | `Clear()` from `SatsaviCommand`, `VdbeExecutor.MaintenanceOps`, `GlobalConfig` reset | Lock; never populated (only `Clear` is called) |
| `ResultSetCache` | `Caching/ResultSetCache.cs` | `GlobalConfig.Instance.ResultSetCache`, process | SQL + parameter hash | 128, LRU | `GlobalConfig` reset | Lock; never read or written outside `Clear` |
| `QueryResultCache` | `Memory/QueryResultCache.cs` | Static, process | Raw query text only | 64 entries, 10,000 rows max | Generation bump in `Invalidate()` (called from `SatsaviCommand` and `SatsaviConnection.SchemaCoordination`) | Lock; `TryGetResult`/`CacheResult` have no callers |
| `PatternMatchCache` | `Memory/PatternMatchCache.cs` | Static, process | (pattern, text, LIKE/GLOB) | 256, oldest-access eviction | `Clear()` only | Lock; used by `BuiltinFunctions.GlobMatch` and default-case `LikeMatch` without ESCAPE |
| `Utf8ConversionCache` | `Caching/Utf8ConversionCache.cs` | `ExecutionFrame.Utf8Cache` (one per executor frame, capacity 128) | UTF-8 bytes (hash + full compare) | Direct-mapped; admitted on second sighting | `ExecutionFrame` reset clears it | Lock |
| `CollationCache` | `Caching/CollationCache.cs` | Static, process | Collation name | Unbounded intern table | `Clear()` | Lock |
| `StringInterningPool` | `Caching/StringInterningPool.cs` | `SatsaviConnection._stringPool` is **static**: one pool for every connection | String | 256 via `Intern`, 512 via `PreloadSchemaNames` | Never cleared by the engine | Lock |
| `StatisticsRegistry` | `Statistics/TableStatistics.cs` | `GlobalConfig.Instance.Statistics`, process | Table name, `OrdinalIgnoreCase` | Unbounded | `GlobalConfig` reset | Lock; written by `SatsaviConnection.RefreshTableStatistics`, never read |
| `KeyInfoCache` (storage) | `Storage/Indexes/PersistentIndexStore.cs` | Static `ConditionalWeakTable` | `IndexInfo` instance | GC-driven | Collection of the `IndexInfo` | Thread-safe |

## Other helpers

| Type | File | State |
|------|------|-------|
| `ExecutionMemoryBudget` | `Memory/ExecutionMemoryBudget.cs` | One per connection (`SatsaviConnection.Lifecycle.cs`); static `s_globalBytes` shared by all connections |
| `SatsaviRandom` | `Common/SatsaviRandom.cs` | Static singleton, lazily seeded, `lock` around generation |
| `SatsaviHash` | `Common/SatsaviHash.cs` | Instance hash table (`Api/Types/CoreTypes.cs`) |
| `SatsaviUtil` | `Common/SatsaviUtil.cs` | Static immutable lookup table `UpperToLower` |
| `SorterComparer` | `Common/SorterComparer.cs` | Interns collation names through `CollationCache` |
| `Utf8Codec` | `Codecs/Utf8Codec.cs` | Static immutable `Encoding` instances |
| `SimdComparisons` | `Simd/SimdComparisons.cs` | Stateless; no callers in `src` since the unused `BatchOperations` was removed (covered by `SimdComparisonTests`) |
| `SatsaviMutex`, `MutexFactory` | `Threading/SatsaviMutex.cs` | Static `_isMultiThreaded`, set by `GlobalConfig` (`ThreadSafe > 0`); mutexes created while it is false are permanent `NoMutex` instances |
| `TableStatistics`, `ColumnStatistics` | `Statistics/TableStatistics.cs` | Plain records; the live copy used by planning is `TableInfo.Statistics` |

## Process-wide state and cross-database sharing

- No cache in this folder is keyed by database. The ones that could return
  data (`QueryResultCache`, `ResultSetCache`) are currently never populated, so
  no stale cross-database result can be served today. Enabling either would
  need a database identity in the key.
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
- `StatisticsRegistry` overwrites entries for same-named tables from different
  databases; harmless only because nothing reads it.
- `[ThreadStatic]` slots: `StatementPool._threadStatement`,
  `SatsaviCommandPool._threadCommand`, `SqlNormalizer._normSb` (in `QueryPlanCache.cs`),
  `ResultSetCache._hashSb`/`_hashParamSb`, and (storage)
  `VfsErrorState.t_lastError`. A pooled statement or command parked in a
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

## Known issues and risks (dead or inert code)

No reference outside its own file (searched `src/`): `StatementCache`,
`MemValuePool`, `SatsaviParameterPool`, `UnmanagedPageCache`,
`TableAnalyzer`, `ComparerCache`, `ByteArrayPoolHelper`.
`UnmanagedMemoryPool` is referenced only by the unused `UnmanagedPageCache`
and `HybridPageCache`. `QueryResultCache`, `ResultSetCache` and the global
`QueryPlanCache` are instantiated and cleared but never populated.
