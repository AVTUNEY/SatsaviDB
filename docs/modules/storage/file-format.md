# File format

**Purpose.** Byte-level description of the files the storage layer writes, as
defined by the code. Compatibility rules live in `docs/file-format-policy.md`;
this doc states what the bytes are.

**Folder / namespace.** Header constants: `src/SatsaviDB/Storage/Pager/PagerState.cs`
(`DbHeader`, `JournalHeader`). Initialisation: `BTree.InitDatabasePage` in
`Storage/BTree/BTree.PageAllocator.cs`. Version gate: `FileFormatVersion` in
`Api/Configuration/SatsaviConstants.cs`. Read-only inspection:
`SatsaviFileFormat.Inspect` in `Api/Core/SatsaviFileFormat.cs`.

All multi-byte integers in the database, journal and WAL files are big-endian.
The `-shm` file is little-endian.

## Database header (page 1, bytes 0-99)

| Offset | Size | Field (`DbHeader`) | Written by `InitDatabasePage` | Notes |
|-------:|-----:|--------------------|-------------------------------|-------|
| 0 | 16 | Magic | `"SatsaviDB v1.0"` + 2 zero bytes | `Pager.IsMagicValid` and `BTree.LockBtree` require trailing zeros |
| 16 | 2 | Page size | page size, `1` means 65536 | 512..65536, power of two |
| 18 | 1 | Write version | 1 | `Pager.ReadDatabaseHeaderState` rejects values other than 1 or 2 (`NotADb`) |
| 19 | 1 | Read version | 1 | same |
| 20 | 1 | Reserved bytes per page | 0 | `UsableSize = PageSize - this` |
| 21-23 | 3 | Max/min embedded fraction, min leaf fraction | 64, 32, 32 | Not read back; local limits are computed in `ComputeLocalLimits` |
| 24 | 4 | Change counter | 1 | Incremented once per rollback-mode commit that changed a page (`Pager.IncrementChangeCounter`, journal mode OFF included); WAL commits leave it unchanged, as in SQLite |
| 28 | 4 | Database size in pages | 1 | Rewritten from `Pager._dbSize` whenever page 1 is in a commit (`WriteDirtyPages`, `WritePagesThroughWal`) and by `Wal.Checkpoint` |
| 32 | 4 | Freelist head page | 0 | See freelist |
| 36 | 4 | Freelist page count | 0 | Meta index 0 |
| 40 | 4 | Schema cookie | 0 | Meta index 1 (`BTree.GetMeta(idx)` reads `36 + idx*4`) |
| 44 | 4 | Schema format | 4 | Must be 1..`FileFormatVersion.Current` (7); else `Corrupt` on open, `NotADb` in `Inspect`. Meta index 2; raised to 5 by the first trigger or virtual-table row, to 6 by the first rowid-rule row, to 7 by the first collated index or full rebuild (see below) |
| 48 | 4 | Default cache size | 0 | Meta index 3 |
| 52 | 4 | Largest root page | 0 | Meta index 4; no writer found |
| 56 | 4 | Text encoding | 1 (UTF-8) | Meta index 5 |
| 60 | 4 | User version | 0 | Meta index 6 |
| 64 | 4 | Incremental vacuum | 0 | Meta index 7 |
| 68 | 4 | Application id | 0 | Meta index 8 |
| 92 | 4 | Version-valid-for | 0 | Set to the change counter by the same rollback-mode commit |
| 96 | 4 | Library version number | 3046000 | `SatsaviVersionOffset` |

Journal mode (WAL vs rollback) is **not** recorded in the header. WAL mode is
detected by the existence of `<db>-wal` (`Pager.OpenExistingWalIfPresent`).

## B-tree page layout

The page header starts at byte 100 on page 1 and byte 0 elsewhere
(`MemPage.HdrOffset`).

| Offset | Size | Field |
|-------:|-----:|-------|
| 0 | 1 | Page type flags (`PageTypeFlags`: IntKey 0x01, ZeroData 0x02, LeafData 0x04, Leaf 0x08) |
| 1 | 2 | First freeblock offset (0 = none) |
| 3 | 2 | Cell count |
| 5 | 2 | Start of cell content area (0 means 65536) |
| 7 | 1 | Fragmented free bytes |
| 8 | 4 | Right-most child page (interior pages only) |

Page types used (`DbHeader` constants): table leaf `0x0D`, table interior
`0x05`, index leaf `0x0A`, index interior `0x02`. The header is 8 bytes on
leaves and 12 on interior pages; the 2-byte big-endian cell pointer array
follows it, and cell content grows down from the end of the usable area.

**Freeblocks** (`AddFreeBlock` in `BTree.CursorExtensions.cs`): a freed cell
of 4 or more bytes becomes a freeblock `[next:2][size:2]` in an
offset-ordered chain, merged with adjacent blocks; smaller gaps add to the
fragment byte (capped at 255). `CompactPage` rewrites cells contiguously and
clears the chain.

## Cells

Varints (`BTree.ReadVarInt*`, `BTree.WriteVarInt`) are SQLite varints: 1-9
bytes, big-endian 7-bit groups with the high bit as continuation. Values above
`2^56 - 1` (including every negative rowid) take 9 bytes: eight 7-bit groups
with the continuation bit for bits 8-63, then the low 8 bits as a full byte
(`BTree.WriteNineByteVarInt`). Older builds wrote that 9-byte form wrongly; see
[ADR-0002](../../adr/0002-sqlite-nine-byte-varint.md).

| Page kind | Cell layout (`BuildCellInto`, `ParseCell`) |
|-----------|---------------------------------------------|
| Table leaf | `varint payloadLen`, `varint rowid`, local payload, optional 4-byte first overflow page |
| Table interior | 4-byte left child, `varint rowid` |
| Index leaf | `varint payloadLen`, local payload (the whole key record), optional overflow pointer |
| Index interior | 4-byte left child, then as index leaf |

**Local vs overflow split** (`ComputeLocalPayloadLength`, `ParseCell`):
`MaxLocal = (U-12)*64/255-23`, `MinLocal = MinLeaf = (U-12)*32/255-23`,
`MaxLeaf = U-35`, where U is the usable size. Table leaves use
`MaxLeaf/MinLeaf`; other pages use `MaxLocal/MinLocal`. If payload `P <= max`
it is stored entirely locally; otherwise local size is
`min + (P-min) % (U-4)` when that is `<= max`, else `min`.

**Overflow pages** (`WriteOverflowPayload`, `ReadOverflow`): a singly linked
chain; bytes 0-3 hold the next page number (0 ends the chain) and bytes 4..U
hold payload. Chains are freed page by page in `FreeCellOverflow`.

## Freelist

A simple singly linked list (not SQLite's trunk/leaf scheme):
`BTree.FreePage` zeroes the freed page, stores the old head in bytes 0-3, and
makes the page the new head (header offsets 32 and 36). `BTree.AllocatePage`
pops the head when the count is non-zero, validates the head and next
pointers against `NPage` (else `Corrupt`), and otherwise appends a new page at
`NPage + 1`. There is no automatic truncation of trailing free pages.

## Schema formats 4 to 7

`FileFormatVersion.Baseline = 4` is written by `InitDatabasePage`;
`FileFormatVersion.Current = CollatedIndexOrder = 7`. Format 5 is format 4
plus `trigger` rows and `CREATE VIRTUAL TABLE` rows in the catalog; format 6 adds
`satsavi_rowid_rule` rows (the table uses SQLite's `INTEGER PRIMARY KEY` alias
rule). No byte is reinterpreted. `CatalogWriter.InsertRow` raises the header to the
row's format (`ReadCookie`, `Ge`, `SetCookie` on meta index 2) in the same
transaction that inserts such a row; it is never lowered. Older builds refuse a
newer format instead of ignoring the rows
([ADR-0016](../../adr/0016-schema-format-5-for-trigger-and-virtual-table-rows.md),
[ADR-0022](../../adr/0022-int-primary-key-rowid-alias.md);
`SchemaFormatUpgradeTests`, `RowidAliasRuleTests`).

Format 7 changes how index b-tree bytes are ordered, not the record encoding: every index of a format-7 file
is sorted by the collation of each key column and compares integers with reals exactly (index key order 2,
[indexes.md](indexes.md#ordering)). Formats 1-6 keep the legacy order (BINARY text, numbers as doubles). A file
is raised to 7 only by the statement that first needs the new order (a collated `CREATE INDEX`, a `CREATE TABLE`
with a collated UNIQUE/PRIMARY KEY column, a full `REINDEX`, `VACUUM`), which rebuilds every index of that file
and writes the header in the same transaction ([ADR-0023](../../adr/0023-collated-and-exact-index-key-order.md);
`IndexKeyOrderUpgradeTests`, `IndexKeyOrderUpgradeCrashTests`). Builds whose `Current` is below 7 refuse it.

Records inside cells use serial-type headers produced by `VdbeMem.SerialType`
/ `SerialPut` (owned by the execution layer; see the execution docs). Index
records are described in [indexes.md](indexes.md).

## Catalog (`satsavi_master`, root page 1)

A table b-tree whose records are `(type, name, tbl_name, rootpage, sql)`.
Row kinds (ADR-0005): `table` (rootpage of its b-tree; 0 when `sql` is
`CREATE VIRTUAL TABLE`), `index`, `view` (rootpage ignored on load; 0 for new
views), `trigger` (rootpage 0), `satsavi_rowid_rule` (name and tbl_name = the
table, rootpage 0, sql `INTEGER PRIMARY KEY`; ADR-0022). FTS5 tables add a regular `<name>_content`
table, R-tree tables `<name>_rowid` (ADR-0030). UNIQUE autoindexes have no row. Other types are ignored on load.
Schema changes increment the schema cookie (header offset 40).

## Rollback journal (`<db>-journal`)

Header, 28 bytes (`JournalHeader`, written by `Pager.WriteJournalHeader`):

| Offset | Field | Value |
|-------:|-------|-------|
| 0 | Magic | `d9 d5 05 f9 20 a1 63 d7` |
| 8 | Record count (int32) | -1 until `Pager.SyncJournal` writes the real count |
| 12 | Nonce | always 0 |
| 16 | Database size in pages at transaction start | |
| 20 | Sector size | always 512 |
| 24 | Page size | |

Each record is `[pgno:4][page image][checksum:4]`, where the checksum is the
unsigned byte sum of the page image (`Pager.Checksum`). There is exactly one
header per journal; records start at byte 28.

A child journal of a multi-file commit ([ADR-0020](../../adr/0020-attached-database-transactions-and-super-journal.md))
has a trailer right after the last record: magic `SVSUPRJ1` (8 bytes), name length (int32), byte-sum
checksum of the name (uint32), then the super-journal path in UTF-8 (at most 4,096 bytes). The
super-journal `<main>-mjXXXXXXXX` holds the child journal paths, each followed by a zero byte.

## WAL (`<db>-wal`)

Header, 32 bytes (`Wal.WriteWalHeader`): magic `0x377f0683` (recovery also
accepts `0x377f0682`), format `3007000`, page size, checkpoint sequence
(always 0), salt-1, salt-2 (fresh random values on every header write),
checksum-1, checksum-2 over bytes 0-23.

Frame = 24-byte header + page image, at offset `32 + (n-1)*(24+pageSize)`
(`Wal.FrameOffset`). Frame header: page number, commit size (non-zero only on
the last frame of a transaction; it is the database size in pages), salt-1,
salt-2, checksum-1, checksum-2. `Wal.WalChecksum` is a Fletcher-style sum over
8-byte words of frame-header bytes 0-7 and the page, seeded with the two salts.
Unlike SQLite it is **not** chained from the previous frame.

## WAL index (`<db>-shm`)

Fixed size 71,824 bytes, memory mapped (`WalIndexFile`), little-endian:

| Offset | Size | Contents |
|-------:|-----:|----------|
| 0, 64 | 2 x 64 | Published header copies; slot chosen by sequence parity; readers take the valid copy with the higher sequence |
| 128, 129 | - | Nominal coordination/writer lock offsets (real locks are the `.coord-lock` / `.writer-lock` files) |
| 256 | 64 x 8 | Process slots: pid, token |
| 4096 | 64 x 32 | Reader slots: pid, generation, max frame, token (u64 at 16), FNV-1a checksum at 24 |
| 6144 | 8192 x 8 | Frame-map ring: `[frameNo][pgno]` at index `frameNo % 8192` |
| 71680 | 2 x 72 | Staged header copies |

Published header: magic `SATSHM01` (u64), version 2, sequence (u64 at 16),
generation, salt-1, salt-2, committed frame, database pages, first mapped
frame, mapped frame count, FNV-1a checksum of bytes 0-55 at 56. Staged header:
magic `SATSTG01`, version 3, sequence, base published sequence, generation,
salts, committed frame, database pages, first mapped frame, owner pid, commit
count, checksum of bytes 0-67 at 68. Writers publish with
`PublishChecksummedBlock` (zero checksum, barrier, body, barrier, checksum);
readers use `CopyStableChecksummedBlock` (checksum read before and after).

## How to change it

Follow `docs/file-format-policy.md`: no reinterpretation of existing bytes
within a schema format; new fields use reserved bytes or a new versioned
structure; bump `FileFormatVersion.Current` and the header checks in
`Pager.ReadDatabaseHeaderState` and `SatsaviFileFormat.Inspect` together; add
an immutable fixture under `tests/SatsaviDB.Tests/Fixtures/<release>/`
(generator: `tools/SatsaviDB.FixtureGenerator`) and run
`FileFormatCompatibilityTests`.

## Known issues and risks

- No fixture pins schema formats 5, 6 or 7 yet: the only fixture is `v1.0/basic.satsavi`
  (format 4). The next release fixture must include a trigger, an FTS5 table and an
  `INT PRIMARY KEY` table, an R-tree table, plus a collated UNIQUE index and integer/real keys near 2^53 (format 7).
- The WAL header checksum is written but not verified by
  `Wal.RecoverFromExistingWal`.
