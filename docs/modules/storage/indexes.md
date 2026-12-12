# Persistent indexes

**Purpose.** Stores secondary indexes as B-trees and translates between
execution-layer values (`Mem`) and encoded index records. Also loads an index
into its in-memory mirror (`IndexInfo.Entries`) when the execution layer wants
one.

**Folder / namespace.** `src/SatsaviDB/Storage/Indexes/PersistentIndexStore.cs`,
static class `PersistentIndexStore`, namespace `SatsaviDB.Storage`.

**Depends on / used by.** Depends on `BtCursor` extension methods, `IndexInfo`
(`Compiler/Schema/IndexInfo.cs`), `VdbeMem.SerialType/SerialPut/SerialGet`
(execution record codec). Called from
`Execution/Operations/VdbeExecutor.DmlOps.cs` (insert/delete, uniqueness),
`Execution/Cursors/VdbeExecutor.IndexSeekOps.cs`,
`VdbeExecutor.IndexConstraintOps.cs`, `VdbeExecutor.CursorOpenOps.cs`, and
`Api/Connection/SatsaviConnection.SchemaCoordination.cs` (full load).

## Record format

An index entry is one record `[header][key fields...][rowid]`
(`RentEncodedRecordWithRowid`, `TryEncodeRecord`):
- header = varint header length, then one varint serial type per field
  (serial types from `VdbeMem.SerialType(value, 4)`, file format 4);
- body = each field encoded with `VdbeMem.SerialPut`;
- the last field is always the integer rowid.

Two storage shapes are supported, chosen by the cursor's root page type:

| Cursor | B-tree key | Payload | Code path |
|--------|-----------|---------|-----------|
| Blob-key (`!cursor.CurIntKey`, normal) | The whole record | none | `Upsert` -> `Insert(PKey=record)`; `Delete` -> `BlobMoveto(record)` |
| Integer-key (`CurIntKey`) | rowid | the record | `Upsert` -> `Insert(NKey=rowid, PData=record)`; `Delete` -> `TableMoveto(rowid)` |

## Ordering

`CreateKeyInfo(index)` returns a `KeyInfo` whose `Comparer` is
`CompareRecords(left, right, index)`:
- decode and compare field by field with `IndexInfo.CompareMemVal` (NULL
  sorts first; numbers compare numerically; other types per that method),
  negated for
  `index.Descending[i]` columns;
- if all compared fields are equal, the record with fewer fields sorts first
  (so an encoded prefix is a lower bound for every full entry with that
  prefix);
- if both are complete, compare rowids;
- on any decode failure, fall back to raw byte comparison.

`KeyInfo` objects are cached per `IndexInfo` instance in a
`ConditionalWeakTable` (`KeyInfoCache`).

## Operations

| Method | What it does |
|--------|--------------|
| `Upsert(cursor, keys, rowid)` | Encode and insert (replaces an equal key) |
| `Delete(cursor, keys, rowid)` | Seek exact record; `NotFound` if absent |
| `SeekPrefix(cursor, index, regs, base, count, strictGreater, out found)` | Lower-bound seek on an encoded prefix; for strict-greater on an ascending integer last column with magnitude below 2^52 it seeks the next double above the integer (`Math.BitIncrement`) instead of walking duplicates. Seeking integer + 1 would skip REAL keys between the two integers (`n > 12` lost 12.5) |
| `HasPrefixConflict(cursor, index, keys, excludedRowid, out conflict)` | UNIQUE check: seek the prefix, conflict if an equal prefix belongs to another rowid |
| `ReadCurrent`, `ReadCurrentRowid`, `CompareCurrentPrefix*` | Decode the current entry, using the local payload span without copying when possible |
| `Load` / `LoadBounded(maxEntries)` | Clear `index.Entries` and rebuild it in sorted order from the B-tree; `LoadBounded` stops and calls `index.MarkStorageStale()` past the limit; on success `MarkStorageCurrent()` and `InvalidateExactKeyCache()` |

## Invariants

- Every index entry has exactly `index.Columns.Count + 1` fields and an
  integer last field; `LoadCore` and `TryDecodeIndexEntry` return `Corrupt`
  otherwise.
- Writes go through `BtCursorExt.Insert`/`Delete`, so they inherit the B-tree
  and pager journalling invariants ([btree.md](btree.md)).

## Process-wide state

| Field | Key | Holds | Lifetime |
|-------|-----|-------|----------|
| `PersistentIndexStore.KeyInfoCache` | `IndexInfo` instance (weak) | `KeyInfo` with comparer closure over that `IndexInfo` | Until the `IndexInfo` is collected. A schema reload creates new `IndexInfo` objects, so stale entries cannot be reused, but an `IndexInfo` mutated in place keeps its first `KeyInfo` (sort flags are captured at creation) |

## Tests

`tests/SatsaviDB.Tests/Storage/SecondaryIndexPersistenceTests.cs`,
`CompositeIndexAndBatchSeekTests.cs`, `BlobKeyBTreeTests.cs`,
`BTreeSeekTests.cs`.

## How to change it

The record format is part of schema format 4: changing serial types, field
order, or the rowid suffix requires a format change (see
[file-format.md](file-format.md)). Changing `CompareRecords` changes the
on-disk sort order of existing indexes and therefore also requires a format
change or a rebuild path.

## Known issues and risks

- Numeric keys are ordered as doubles (`IndexInfo.CompareNumeric`), not exactly: an INTEGER and a REAL that are
  equal as doubles (`9007199254740993` and `9007199254740992.0`, values near 2^63) tie and are ordered by rowid.
  Changing it reorders existing indexes (ADR-0023). The planners therefore never seek with a literal of magnitude
  2^53 or more (`QueryPlanningHelpers.IsInexactIndexKey`); bound parameters, DISTINCT skip-scans and index order
  for such values can still differ from SQLite.
- `CompareRecords` and `ComparePrefix` call `IndexInfo.CompareMemVal`, which
  has no collation parameter (no `Collat` reference in
  `Compiler/Schema/IndexInfo.cs`), so persistent index order is binary for text
  even on `COLLATE NOCASE`/`RTRIM` columns. Unverified: whether the planner
  avoids such indexes for collated comparisons.
- Integer-key index trees written before ADR-0002 that hold a negative or
  `>= 2^56` rowid keep the old wrongly encoded cell key
  ([ADR-0002](../../adr/0002-sqlite-nine-byte-varint.md)); blob-key records
  encode the rowid with `SerialPut` and were never affected.
