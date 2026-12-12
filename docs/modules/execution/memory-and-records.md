# Memory cells (Mem) and the record codec

**Purpose.** `Mem` is the value cell used for registers, bound parameters, result rows, sorter rows and aggregate keys. This doc covers its ownership flags, the copy helpers, the record (row) encoding used for B-tree payloads and ephemeral rows, and the string / UTF-8 caches that hand out shared byte arrays.
**Folder / namespace.** `Execution/Core/VdbeTypes.cs` (`Mem`, `MemFlags`), `Execution/Memory/*` (`VdbeMem`, `VdbeExecutor.MemOps.cs`, `VdbeExecutor.RegisterOps.cs`, `VdbeExecutor.MemoryOwnership.cs`, `VdbeRegisterPool`), `Execution/Records/*` (`VdbeExecutor.RecordCodec.cs`, `VdbeExecutor.RecordOps.cs`, `EphemeralCursorStore`, `EphemeralRowListPool`). Namespace `SatsaviDB.Execution`.
**Depends on / used by.** Uses `ArrayPool<byte>.Shared`, `Utf8BufferPool`, `RowSetPool`, `EphemeralSetPool`, `PooledRowidListPool`. Used by every opcode, by `SatsaviStatement` column accessors and by Functions (`SatsaviContext.Result`, `BuiltinFunctions.Copy`).

## Mem layout

`Mem` is a mutable struct: `I` (long), `R` (double), `Z` (byte[]), `N` (valid byte count), `Flags`, `Enc`, `ESubtype`, `NZero`, `Obj` (pooled sets/lists), `XDel` (release callback for `Z`), `RowSet`, `BloomFilter`, `SmallIntSetBits/Valid`.

Type flags: `Null`, `Str`, `Int`, `Real`, `Blob`, `IntReal`. Ownership flags for `Z`:

| Flags on `Z` | Meaning (as implemented) |
|---|---|
| `Dyn` | Mem owns `Z` exclusively and may write into it in place; `Release` calls `XDel(Z)` when set (usually `ArrayPool<byte>.Shared.Return`; `null` for plain `new byte[]` buffers) |
| `Ephem` | Alias of someone else's buffer, valid only while the source lives |
| `Static` | Alias of a shared, never-freed, immutable array (short-text cache, `s_utf8Cache`) |
| none of the three, `Z != null` | Borrowed: the caller's array (`SetString`, `SetBlob`, `BindBlob`, `ExecuteBlob` literal). Read-only, never written into, never returned to a pool |

Only `Dyn` grants write access. `Mem.PrepareOwnedBuffer` is the single path that hands out a writable span: it reuses `Z` only when `Dyn` is set and the buffer is large enough, otherwise it calls `Release` and rents a new `ArrayPool<byte>.Shared` buffer. `SetStringSpan`, `SetBlobSpan`, `PrepareTextWrite` (used by `SatsaviStatement.BindText`) and `PrepareBlobWrite` go through it.

## Invariants
- Ephemeral de-duplication (`VdbeExecutor.SubqueryOps`) moves rows into a new list; the old list is
  emptied with `EphemeralRowList.ClearNoReturn` so the moved buffers are not returned to the pool twice.
- `Mem.Release` drops `Z` whatever the type flags are: it calls `XDel(Z)` only when `Dyn` is set, then nulls `Z`, `N` and `XDel` and clears `Dyn`/`Static`/`Ephem`. A Mem whose type was overwritten (for example to `Null`) can therefore never keep a buffer into the next value.
- Every type change goes through a releasing setter: `SetNull`, `SetInt64`, `SetDouble`, `SetString`, `SetBlob`, `SetStringSpan`, `SetBlobSpan`, `PrepareBlobWrite`. `VdbeMem.SerialGet` (serial type 0), `Opcode.SoftNull`, `ApplyAffinity` (Real), `SetInSubqueryRegister` and the `Stringify` helpers use them; do not assign `Flags` to change the type of a Mem that may hold `Z`.
- `VdbeMem.ApplyAffinity` is SQLite's `applyAffinity`: TEXT stringifies INTEGER/REAL (never a blob); NUMERIC,
  INTEGER and REAL convert text only when the whole text (spaces allowed around it) is a number
  (`SqlNumericText.ClassifyText`), and turn an integral REAL inside the open int64 range into INTEGER; blobs are
  never converted. `ApplyStorageAffinity` (column writes, `Opcode.Affinity` with P3 = 1, ADD COLUMN defaults)
  additionally stores REAL-affinity integers as REAL, where SQLite keeps them as integers and applies
  `RealAffinity` on read; the visible value is the same.
- An INTEGER and a REAL compare exactly (`VdbeMem.CompareIntegerToReal`, SQLite's `sqlite3IntFloatCompare`), not as
  two doubles: `9223372036854775807 < 9.2233720368547758e18` and `9007199254740993 > 9007199254740992.0`. `Compare`,
  `CompareNumbers`, `BuiltinFunctions.MemCompare` (min/max, DISTINCT aggregates), the `TableAgg`/`GroupAgg` min/max
  steps and `TopKHeap` use it. Persistent index order does not (indexes.md). IN-set keys (`MemToString`) key an
  integral REAL as the equal integer.
- `VdbeMem.CompareWithAffinity` (comparison opcodes with a P5 affinity) converts struct copies, never the
  registers: `TryNumericView` builds a fresh numeric `Mem` from numeric text, TEXT affinity formats the number
  into a stack buffer and compares bytes (`CompareText`, which also serves `Compare` for every collation).
- REAL to text (`VdbeMem.FormatDouble`, used by `Stringify`, `CAST`, `||` and the function layer) follows SQLite's `%!.15g`: 15 significant digits, `.0` added to integral values, exponent form `1.0e+15` / `1.5e-07`, `0.0` for both zeros, `Inf`/`-Inf`. `Opcode.Cast` leaves NULL unchanged.
- `SetStringSpan` / `SetBlobSpan` / `PrepareBlobWrite` write in place only into a `Dyn` buffer that is large enough; anything else is released and replaced by a rented buffer (`Mem.PrepareOwnedBuffer`).
- `SetString` / `SetBlob` borrow the passed array (no ownership flag), so it is never written into or returned to a pool.
- The executor helpers `Copy` and `ShallowCopy` (`VdbeExecutor.MemOps.cs`) are both aliasing copies: they copy `Z` by reference, drop `Dyn`, and add `Ephem` unless `Static`/`Ephem` is already set. `CopySingleResult` is a cheaper variant for non-buffer values. Opcodes follow SQLite: `SCopy` aliases (valid only while the source is unchanged); `Copy` (`ExecuteCopy` -> `CopyOwned`) gives the target its own `Dyn` buffer unless the source is `Static`; `Move` transfers the source cell, buffer ownership included, and leaves the source NULL. `Copy` used to alias and `Move` aliased and then released the source, returning the buffer to `ArrayPool<byte>.Shared` while the target still pointed at it (`CopyOpcodeOwnershipTests`).
- Deep copies: `Mem.CloneMem` (rents from `ArrayPool<byte>.Shared`, `XDel = s_returnByteArrayToPool`, which is a no-op, so the buffer is never returned), `BuiltinFunctions.Copy` (new `byte[]`, used for group-by keys), `SorterState.SorterCloneInto` (sorter's own pool).
- Function-argument buffers are filled by bitwise struct copy (`arguments[i] = registers[...]` in `VdbeExecutor.FunctionOps.cs`, `StepGroupAggCore`) and later `Array.Clear`ed without `Release`, so ownership stays with the register.
- `ReleaseTransientCollections` returns `Obj` (`EphemeralStringSet`, `PooledRowidList`, `PooledRowidSet`) and the pooled `RowSet` to their pools.

## Key types
| Type | File | Role |
|---|---|---|
| `Mem`, `MemFlags` | `Core/VdbeTypes.cs` | Value cell and flags |
| `VdbeMem` | `Memory/VdbeMem.cs` | Conversions (`ToInteger`, `ToReal`, `Stringify`, `ApplyAffinity`, `ApplyStorageAffinity`), `Compare` (BINARY, NOCASE, RTRIM), `SerialType`, `SerialTypeLen`, `SerialPut`, `SerialGet`, short-text cache |
| `VdbeRegisterPool` | `Memory/VdbeRegisterPool.cs` | Per-template pool of `Mem[]` keyed by length, max 4 per size, `Array.Clear` on return |
| `EphemeralCursorStore` + pool | `Records/EphemeralCursorStore.cs` | Ref-counted rows / arena / fingerprint sets of an ephemeral cursor |
| `EphemeralRowList` + pool | `Records/EphemeralRowListPool.cs` | `List<byte[]>` that tracks which rows were rented from `ArrayPool<byte>.Shared` |
| `TextDecodeCache` | `Core/VdbeApi.cs` | Per-statement string cache for `ColumnText`/`ColumnValue` (values of 64 bytes or less) |

## Record format
SQLite-compatible: varint header size, varint serial types, then values (`VdbeExecutor.ExecuteMakeRecord`, `VdbeMem.SerialPut`). `VdbeMem.SerialType` uses types 0 (NULL), 8/9 (0/1, file format 4), 1–6 (ints; values outside ±2^39 use type 6, 8 bytes, so type 5 is never emitted for 40–48-bit values), 7 (double), `N*2+13` (text), `N*2+12` (blob).
- `MakeRecord` writes into `aMem[P3]` through `PrepareBlobWrite`, or through a temporary rented array when an input register aliases the output buffer.
- `MakeRecord` with `P5 = VdbeOpFlags.DistinctKeyRecord` builds a DISTINCT key, not a stored record (`ExecuteDistinctKeyRecord`): an integral REAL is encoded as the equal INTEGER (`12.0` and `12` give one key, as SQLite compares them numerically), and text is folded per field by the `P4` int array (`DistinctKeyNoCase`: ASCII A-Z lowered; `DistinctKeyRtrim`: trailing spaces removed). The result row keeps the original values. Normalised copies live in a rented `MemArrayPool` array and are released before return.
- `PatchRecord` with `PatchInPlaceAndSkipInsert` does not rewrite a value whose encoding is already identical (no rollback entry, no dirty page) but still counts the change, as SQLite does.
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
- The short-text cache arrays are thread-local in ownership but can be referenced by Mems that later run on another thread or belong to another connection. They are content-verified on lookup and immutable: a Mem refers to them only with `Static`, which is never writable, and `Release` drops the reference whenever the Mem changes type. Sharing them is therefore sharing identical bytes, not one connection's buffer.

## Tests
`tests/SatsaviDB.Tests/Execution/MemStructTests.cs`, `MemArrayPoolTests.cs`, `EphemeralRowListTests.cs`, `EphemeralCursorStoreTests.cs`, `EphemeralRecordArenaTests.cs`, `Utf8ConversionCacheTests.cs`, `StringInterningTests.cs`, `VdbeHotPathTests.cs`; `Performance/ConcatAllocationTests.cs`, `ApiAllocationBaselineTests.cs`.

## How to change it
- To give a Mem a buffer it does not own, set `Ephem` or `Static`. Use `SetString`/`SetBlob` only for arrays that nobody else references.
- To make a Mem NULL, call `SetNull()` (it releases). Never assign `Flags = MemFlags.Null` on a Mem that may hold `Z` unless you also clear `Z`.
- To add a pooled buffer: define the owner (which Mem or structure returns it) and make sure no `Ephem` alias outlives the return.

## Known issues and risks

1. **Fixed: cross-connection value corruption.** `VdbeMem.SerialGet` (serial type 0), `Opcode.SoftNull` and similar sites used to set `Flags = Null` without `Release`, so `Z` survived without its `Static`/`Ephem` bit, and the old rule "no ownership flag means writable" let the next `SetStringSpan` copy into that array. When it was a short-text cache entry, a reader on another connection on the same thread saw its value change (`CrossDatabaseStateIsolationTests.OpenReaderValue_IsNotOverwrittenWhenAnotherConnectionOnTheSameThreadDecodesNullThenText`). Writes now require `Dyn` and every type change releases (`MemOwnershipTests`). This was not the cause of the `satsavi_master` leak in PLAN W1.1; that was stale page buffers (see [storage pager doc](../storage/pager-and-cache.md#process-wide-state)).
2. **Fixed: `BindText` overwrote a caller's blob.** `BindBlob` borrows the caller's `byte[]`; `BindText` used its own reuse check and encoded into any large-enough `Z`. It now encodes into `Mem.PrepareTextWrite`, which only reuses a `Dyn` buffer (`ExecutionStateReuseTests.BindingTextAfterABlob_DoesNotWriteIntoTheCallersArray`).
3. Blob literals (`ExecuteBlob` → `SetBlob(op.P4.Blob)`) are borrowed and cannot be written through, because only `Dyn` buffers are writable.
4. **Fixed: cached payload header could be overwritten.** `TryRestoreRowidPayloadHeader` points `cur.AType`/`cur.AOffset` at a shared `RowidPayloadHeader` (`VdbeCursor.UsePayloadHeader`, which stashes the cursor's own arrays). Only `ParseRowHeader` checked the flag; `TryCacheRecordHeader` wrote into the shared arrays. Both, and `ResetTransientState`, now call `VdbeCursor.EnsureOwnedRowHeader`, which restores the cursor's own arrays first. Not reproduced through SQL (`RowidJoin_KeepsCachedPayloadHeadersIntactWhenOtherRowsAreDecoded` passes before and after); pinned by `CursorLeavingACachedPayloadHeader_GetsItsOwnHeaderArraysBack`.
5. **`likelihood()` on a blob returns the whole backing array.** Outside this folder: `BuiltinFunctions.Likelihood` calls `ctx.SetBlob(m.Z)`, which uses `Z.Length` rather than `m.N`. For rented `Dyn` buffers this includes stale bytes from earlier users of the pooled array. Unverified by repro.
6. `VdbeExecutor.s_utf8Cache` is unbounded and process-wide.
