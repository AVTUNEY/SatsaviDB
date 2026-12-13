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
- decode and compare field by field with `IndexInfo.CompareKeyField(a, b, column)`
  (NULL < numbers < text < blob), negated for `index.Descending[i]` columns.
  The field comparison depends on the file's index key order
  (`IndexInfo.KeyOrder`, set from the header at schema load, ADR-0023):
  - `Legacy` (schema formats 1-6): `CompareMemVal`, text in byte order,
    INTEGER vs REAL as doubles;
  - `Collated` (format 7): text by `KeyCollations[column]` (`VdbeMem.CompareText`:
    BINARY, NOCASE, RTRIM), numbers exactly (`VdbeMem.CompareNumbers`, which also
    treats `IntReal` as an integer);
- if all compared fields are equal, the record with fewer fields sorts first
  (so an encoded prefix is a lower bound for every full entry with that
  prefix);
- if both are complete, compare rowids;
- on any decode failure, fall back to raw byte comparison.

`KeyInfo` objects are cached per `IndexInfo` instance in a
`ConditionalWeakTable` (`KeyInfoCache`). The comparer reads the key order and
collations from the `IndexInfo` on every call, so switching an index to
`Collated` in place (`SatsaviConnection.AdoptCollatedKeyOrder` during an upgrade)
takes effect for cached `KeyInfo` objects too.

The in-memory mirror (`IndexInfo.Entries`, `FindFirstGE`, `FindInsertPos`,
`FindExact`, `CompareKeys`) uses the same `CompareKeyField`, so the mirror and the
b-tree always agree. The exact-integer position cache
(`TryFindExactIntKeyPosition`, `TryFindExactIntKeyRange`) is disabled while any
entry has a REAL key in the searched columns: an equal run for integer `K` can
contain REAL keys equal to `K` that the cache does not cover (`v = 12` lost
`12.0` before W5.53).
A rollback of a transaction that wrote discards every mirror
(`SatsaviConnection.DiscardLoadedIndexes`); a mirror loaded inside that transaction
contains its changes.

### Upgrade to the collated order
A statement that needs order 2 on a file below format 7 runs the upgrade block
(`IndexKeyOrderUpgrade.Emit`, opcode `UpgradeIndexKeyOrder`) inside its write
transaction: switch every `IndexInfo` of the file, re-sort in-memory indexes,
`Clear` and re-insert every persistent index from its table
(`MetadataCompiler.EmitIndexRebuild`, so UNIQUE collisions under the collation
fail), write format 7 and bump the schema cookie. Root pages and catalog rows do
not change. Rollback restores pages and header together and the connection
reloads the legacy schema. Triggers and details: ADR-0023,
[file-format.md](file-format.md#schema-formats-4-to-7).

`PRAGMA integrity_check` walks every persistent index of the main file with this
comparer (`PersistentIndexStore.FindOutOfOrderEntry`) and reports
`Index "x" entry N is out of order` before comparing entries with the table.

- The in-memory copy (`IndexInfo.Entries`) has the same order: `CompareKeys` and `CompareFirstKey` negate descending columns.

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
`BTreeSeekTests.cs`; key order and upgrade: `Sql/CollatedIndexOrderDifferentialTests.cs`,
`Durability/IndexKeyOrderUpgradeTests.cs`, `Durability/IndexKeyOrderUpgradeCrashTests.cs`.

## How to change it

The record format is part of schema format 4: changing serial types, field
order, or the rowid suffix requires a format change (see
[file-format.md](file-format.md)). Changing `CompareKeyField` for an existing
key order changes the on-disk sort order of existing indexes and therefore
requires a new key order, a format bump and a rebuild path (ADR-0023). Keep the
`Legacy` branch bit for bit: it is how files at formats 1-6 are read.

## Known issues and risks

- Files below format 7 keep the double-based order: an INTEGER and a REAL that are equal as doubles
  (`9007199254740993`, `9007199254740992.0`) tie and are ordered by rowid, so the planners never seek such a file
  with a literal of magnitude 2^53 or more (`QueryPlanningHelpers.IsInexactIndexKey`); bound parameters, DISTINCT
  skip-scans and index order for such values can still differ from SQLite until the file is upgraded.
- The upgrade rebuilds every index of the file inside one transaction; on a large file the journal (or WAL)
  holds a copy of every rewritten index page until commit.
- Integer-key index trees written before ADR-0002 that hold a negative or
  `>= 2^56` rowid keep the old wrongly encoded cell key
  ([ADR-0002](../../adr/0002-sqlite-nine-byte-varint.md)); blob-key records
  encode the rowid with `SerialPut` and were never affected.
