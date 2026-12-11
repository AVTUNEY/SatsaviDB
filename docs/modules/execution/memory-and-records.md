# Memory cells (Mem) and the record codec

**Purpose.** `Mem` is the value cell used for registers, bound parameters, result rows, sorter rows and aggregate keys. This doc covers its ownership flags, the copy helpers, the record (row) encoding used for B-tree payloads and ephemeral rows, and the string / UTF-8 caches that hand out shared byte arrays.
**Folder / namespace.** `Execution/Core/VdbeTypes.cs` (`Mem`, `MemFlags`), `Execution/Memory/*` (`VdbeMem`, `VdbeExecutor.MemOps.cs`, `VdbeExecutor.RegisterOps.cs`, `VdbeExecutor.MemoryOwnership.cs`, `VdbeRegisterPool`), `Execution/Records/*` (`VdbeExecutor.RecordCodec.cs`, `VdbeExecutor.RecordOps.cs`, `EphemeralCursorStore`, `EphemeralRowListPool`). Namespace `SatsaviDB.Execution`.
**Depends on / used by.** Uses `ArrayPool<byte>.Shared`, `Utf8BufferPool`, `RowSetPool`, `EphemeralSetPool`, `PooledRowidListPool`. Used by every opcode, by `SatsaviStatement` column accessors and by Functions (`SatsaviContext.Result`, `BuiltinFunctions.Copy`).

## Mem layout

`Mem` is a mutable struct: `I` (long), `R` (double), `Z` (byte[]), `N` (valid byte count), `Flags`, `Enc`, `ESubtype`, `NZero`, `Obj` (pooled sets/lists), `XDel` (release callback for `Z`), `RowSet`, `BloomFilter`, `SmallIntSetBits/Valid`.

Type flags: `Null`, `Str`, `Int`, `Real`, `Blob`, `IntReal`. Ownership flags for `Z`:

| Flags on `Z` | Meaning (as implemented) |
|---|---|
| `Dyn` | Mem owns `Z`; `Release` calls `XDel(Z)` (usually `ArrayPool<byte>.Shared.Return`) |
| `Ephem` | Alias of someone else's buffer, valid only while the source lives |
| `Static` | Alias of a shared, never-freed array (short-text cache, `s_utf8Cache`) |
| none of the three, `Z != null` | Treated as owned and **writable in place** by `SetStringSpan`, `SetBlobSpan`, `PrepareBlobWrite`, `SatsaviStatement.BindText` |

## Invariants
- `Mem.Release` frees only when `Flags` contains `Str`, `Blob` or `Dyn`; it nulls `Z` and `N` then (`Mem.Release`).
- `Set*` value setters (`SetNull`, `SetInt64`, `SetDouble`, `SetString`, `SetBlob`) call `Release` first.
- `SetStringSpan` / `SetBlobSpan` copy. With `Dyn` they reuse the buffer in place; with `Ephem` they rent a fresh buffer; with `Static` they release and rent; with no ownership flag they copy into the existing `Z` if it is large enough (`Mem.SetStringSpan`).
- `PrepareBlobWrite` reallocates only when `Z` is too small or `Static`/`Ephem` is set; otherwise it writes into `Z`.
- `SetString` / `SetBlob` take ownership of the passed array **without** a `Static`/`Dyn` flag (flags `Str|Term` or `Blob`).
- Executor `Copy` and `ShallowCopy` (`VdbeExecutor.MemOps.cs`) are both aliasing copies: they copy `Z` by reference, drop `Dyn`, and add `Ephem` unless `Static`/`Ephem` is already set. `CopySingleResult` is a cheaper variant for non-buffer values.
- Deep copies: `Mem.CloneMem` (rents from `ArrayPool<byte>.Shared`, `XDel = s_returnByteArrayToPool`, which is a no-op, so the buffer is never returned), `BuiltinFunctions.Copy` (new `byte[]`, used for group-by keys), `SorterState.SorterCloneInto` (sorter's own pool).
- Function-argument buffers are filled by bitwise struct copy (`arguments[i] = registers[...]` in `VdbeExecutor.FunctionOps.cs`, `StepGroupAggCore`) and later `Array.Clear`ed without `Release`, so ownership stays with the register.
- `ReleaseTransientCollections` returns `Obj` (`EphemeralStringSet`, `PooledRowidList`, `PooledRowidSet`) and the pooled `RowSet` to their pools.

## Key types
| Type | File | Role |
|---|---|---|
| `Mem`, `MemFlags` | `Core/VdbeTypes.cs` | Value cell and flags |
| `VdbeMem` | `Memory/VdbeMem.cs` | Conversions (`ToInteger`, `ToReal`, `Stringify`, `ApplyAffinity`), `Compare` (BINARY, NOCASE, RTRIM), `SerialType`, `SerialTypeLen`, `SerialPut`, `SerialGet`, short-text cache |
| `VdbeRegisterPool` | `Memory/VdbeRegisterPool.cs` | Per-template pool of `Mem[]` keyed by length, max 4 per size, `Array.Clear` on return |
| `EphemeralCursorStore` + pool | `Records/EphemeralCursorStore.cs` | Ref-counted rows / arena / fingerprint sets of an ephemeral cursor |
| `EphemeralRowList` + pool | `Records/EphemeralRowListPool.cs` | `List<byte[]>` that tracks which rows were rented from `ArrayPool<byte>.Shared` |
| `TextDecodeCache` | `Core/VdbeApi.cs` | Per-statement string cache for `ColumnText`/`ColumnValue` (values of 64 bytes or less) |

## Record format
SQLite-compatible: varint header size, varint serial types, then values (`VdbeExecutor.ExecuteMakeRecord`, `VdbeMem.SerialPut`). `VdbeMem.SerialType` uses types 0 (NULL), 8/9 (0/1, file format 4), 1–6 (ints; values outside ±2^39 use type 6, 8 bytes, so type 5 is never emitted for 40–48-bit values), 7 (double), `N*2+13` (text), `N*2+12` (blob).
- `MakeRecord` writes into `aMem[P3]` through `PrepareBlobWrite`, or through a temporary rented array when an input register aliases the output buffer.
- Decoding: `ParseRowHeader(cur, data)` fills `cur.AType` / `cur.AOffset` / `cur.NField` and sets `cur.ARow = data`. `TryCacheRecordHeader` does the same from a stack-copied payload prefix (128 bytes). `TryReadColumnFast` and friends (`RecordCodec.cs`) decode single columns directly from `BtCursor.PayloadPrefix` / `Payload` without materialising the row.
- `SerialGet` decodes one value. Text of 64 bytes or less goes through the short-text cache (`SetDecodedText`).

## String and UTF-8 caches

| Cache | Scope | Key / verification | Hands out shared arrays? |
|---|---|---|---|
| `VdbeMem.s_shortTextCache` `[ThreadStatic]` `Dictionary<ulong, byte[]>` (max 1024, cleared when full) and `s_shortTextSeen` `ulong[1024]` | Thread | FNV hash; hit verified with `SequenceEqual`; admitted on second sighting | Yes, as `Static` Mems |
| `VdbeExecutor.s_utf8Cache` `ConcurrentDictionary<string, byte[]>` | Process, unbounded | string | Yes, as `Static` Mems (`StringMem`, `MakeStrMem`; used for `pragma_table_info` rows) |
| `VdbeExecutor._intMemStringCache`, `_textMemStringCache` `[ThreadStatic]` | Thread | long / string; capped 4096 / 512 then cleared | No (strings for `MemToString` set keys) |
| `ExecutionFrame.Utf8Cache` (`Utf8ConversionCache`, 128) | Statement | hash + byte compare | No (strings) |
| `SatsaviStatement._textDecodeCache` | Statement | hash + byte compare, admitted on second sighting | No (strings) |
| `BoxedInt64Cache` | Process | immutable | Boxed longs only |
| `VdbeExecutor._fkQueryBuilder` `[ThreadStatic]` | Thread | n/a | No |

## Process-wide state (memory and records)
- `EphemeralCursorStorePool.Pool` (static stack, 256), `EphemeralRowListPool._pool` (static `ObjectPool`, 256). `EphemeralRowList.Reset` returns pooled row arrays to `ArrayPool<byte>.Shared`. `EphemeralCursorStore.Release` returns lists, arena, fingerprint sets and itself when the ref count reaches 0.
- `ArrayPool<byte>.Shared` holds most `Dyn` buffers; it is shared by every connection and thread in the process.
- The short-text cache arrays are thread-local in ownership but can be referenced by Mems that later run on another thread or belong to another connection.

## Tests
`tests/SatsaviDB.Tests/Execution/MemStructTests.cs`, `MemValuePoolTests.cs`, `MemArrayPoolTests.cs`, `EphemeralRowListTests.cs`, `EphemeralCursorStoreTests.cs`, `EphemeralRecordArenaTests.cs`, `Utf8ConversionCacheTests.cs`, `StringInterningTests.cs`, `VdbeHotPathTests.cs`; `Performance/ConcatAllocationTests.cs`, `ApiAllocationBaselineTests.cs`.

## How to change it
- To give a Mem a buffer it does not own, set `Ephem` or `Static`. Use `SetString`/`SetBlob` only for arrays that nobody else references.
- To make a Mem NULL, call `SetNull()` (it releases). Never assign `Flags = MemFlags.Null` on a Mem that may hold `Z` unless you also clear `Z`.
- To add a pooled buffer: define the owner (which Mem or structure returns it) and make sure no `Ephem` alias outlives the return.

## Known issues and risks

1. **Cross-connection value corruption (reproduced).** `VdbeMem.SerialGet` case 0 does `m.Flags = MemFlags.Null` without `Release`, so `Z` survives and the `Static`/`Ephem` bit is lost. The next `SetStringSpan`/`SetBlobSpan` into that Mem finds no ownership flag and copies the new value **into the old array** (`Mem.SetStringSpan`, final `else` branch). If the old array was a `Static` short-text cache entry, every other Mem aliasing it (other statements' `PResultRow`, other connections on the thread) changes value. Repro (two `:memory:` connections, one thread): warm `'aa'` into the cache by reading it three times on connection A; open a reader on A positioned on a row `'aa'` without decoding it; on connection B scan a column with values `'aa'`, `NULL`, `'zz'`; then `readerA.GetString(0)` returns `'zz'`. Unverified: whether this is the mechanism behind the parallel-test report of a `:memory:` connection seeing another database's `satsavi_master` row; it does let one connection observe another connection's bytes. The same pattern applies to `Opcode.SoftNull` (`Flags = Null | Cleared`), `Vdbe.CloneTemplate` (`Flags = Null` on reused registers), `PrepareBlobWrite` and `ExecuteMakeRecord`. If the old `Z` was an `Ephem` alias of a buffer already returned to `ArrayPool<byte>.Shared` or `SorterState.s_bytePool`, the write lands in memory another thread may own.
2. **`BindText` overwrites a caller's blob (reproduced).** `SatsaviStatement.BindBlob` stores the caller's `byte[]` via `SetBlob` (no ownership flag). A later `BindText` on the same slot sees an "owned" `Z` that is large enough and encodes the string into it. Repro: `cmd.Parameters.AddWithValue("p", new byte[]{1..8})`, execute, set `p.Value = "XYZ"`, execute: the caller's array becomes `58-59-5A-04-...`.
3. **Blob literal can be overwritten.** `VdbeExecutor.ExecuteBlob` calls `SetBlob(op.P4.Blob, op.P1)`, giving the register an "owned" alias of the compiled op's literal, which is shared by all clones (`Vdbe.CloneTemplate` shares `AOp`). Any later in-place write to that register (`SetBlobSpan`, `SetStringSpan`, `PrepareBlobWrite`) modifies the program constant. Unverified: whether the compiler ever reuses a `Blob` target register for other values.
4. **Cached payload header can be overwritten.** `TryRestoreRowidPayloadHeader` points `cur.AType`/`cur.AOffset` at a shared `RowidPayloadHeader` and sets `RowHeaderUsesPayloadCache`. Only `ParseRowHeader` checks that flag; `TryCacheRecordHeader` writes into `cur.AType`/`cur.AOffset` in place, which would corrupt the cached header for another rowid. Unverified by repro.
5. **`likelihood()` on a blob returns the whole backing array.** Outside this folder: `BuiltinFunctions.Likelihood` calls `ctx.SetBlob(m.Z)`, which uses `Z.Length` rather than `m.N`. For rented `Dyn` buffers this includes stale bytes from earlier users of the pooled array. Unverified by repro.
6. `VdbeExecutor.s_utf8Cache` is unbounded and process-wide.
