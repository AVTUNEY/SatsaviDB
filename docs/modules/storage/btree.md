# B-tree

**Purpose.** Stores rowid tables (integer-key B+trees with data in leaves) and
index trees (blob-key trees whose key is the whole record) inside pager pages.
Exposes cursors for seek/scan/insert/delete, transaction entry points that
forward to the pager, meta-value access on page 1, and `PRAGMA
integrity_check`.

**Folder / namespace.** `src/SatsaviDB/Storage/BTree/`, namespace
`SatsaviDB.Storage`. `BTree` is a partial class split across `BTree.cs`,
`BTree.Transactions.cs`, `BTree.PageAllocator.cs`, `BTree.CursorNav.cs`,
`BTree.Serialization.cs`, `BTreeBalance.cs`; cursor operations are extension
methods on `BtCursor` in `BTree.CursorExtensions.cs` (class `BtCursorExt`).

**Depends on / used by.** Depends on `Pager` (pages, write intent, commit).
Used by the VDBE cursor opcodes, `PersistentIndexStore`, and
`SatsaviConnection` (open, checkpoint, snapshot refresh, writer attach).

## Invariants

- **Every mutation calls `Pager.Write` on the page first.** `BtCursorExt.Insert`,
  `Delete`, `TryOverwriteLocalPayload`, `ReclaimEmptyLeaf`, `GrowRoot`,
  `SplitAndInsert`, `InsertIntoInteriorPage`, `AllocatePage`, `FreePage`,
  `BTree.UpdateMeta` all call `bt.Pager.Write(...)` before touching bytes. This
  is what journals the before-image (rollback mode) and puts the page on the
  dirty list.
- **Page 1 is written whenever the freelist or page count changes** in rollback
  mode (`AllocatePage` writes page 1 when `!Pager.UsesWal`; `FreePage` always
  writes it). In WAL mode the page count travels in the commit frame instead.
- **Maximum depth 20** (`BTreeConstants.MaxDepth`); `MoveToChild` returns
  `Corrupt` beyond it; `IntegrityChecker` reports it.
- **Every varint writer goes through `BTree.WriteVarInt`** (cells, interior
  dividers, record and index headers) and round-trips every `ulong` through
  `BTree.ReadVarInt64`; `VarIntRoundTripTests` pins the boundaries.
- **Freelist and overflow pointers are range-checked** against `BtShared.NPage`
  (`AllocatePage`, `FreeCellOverflow`, `ReadOverflow`, `CheckOverflowChain`) and
  overflow walks are bounded by `NPage` to stop cycles.
- **Snapshot change trips every cursor.** `BTree.RefreshReadSnapshot` and
  `RefreshWriterSnapshot` call `TripAllCursors(Abort)` and drop page 1 when the
  WAL snapshot changes (see [concurrency-and-locking.md](concurrency-and-locking.md)).
- **The cursor path names the child it is in.** Interior dividers are copies of
  the first key of the right child, so a seek whose key equals a divider descends
  into child `mid + 1`. `TableMoveto` and `BlobMoveto` store that child index in
  `cur.Ix` before `MoveToChild` saves it to `AiIdx`; `Next` and the split code
  (`InsertIntoInteriorPage` at `AiIdx`) depend on it. Storing `mid` made an
  insert that replaced such a key and split its leaf put the new divider one
  slot early, which left unordered interior keys and duplicate rows (upsert or
  OR REPLACE of rows that grow, `BTreeDividerSeekTests`).
- **Interior cells are duplicated separators in both tree kinds.** Logical
  records (table rows and index entries) live only on leaves, so
  `CountEntriesOnPage` (`BTree.CursorNav.cs`) counts leaf cells only.
- **An interior root may have zero cells.** It still owns its right child.
  The shape exists transiently when a delete removes one of a root's two
  children and the remaining child is too large to collapse into page 1, so
  `MoveToRoot` treats a cell-less interior root as a valid position.
- **Empty-leaf reclaim keeps separators aligned** (`ReclaimEmptyLeaf`). Cell
  `i` of an interior page stores child `i` and the separator for child `i+1`.
  When a middle child disappears, the following separator is kept and the
  preceding child pointer is moved into its cell before the preceding
  separator is removed.
- **In-memory databases never clear the page cache on refresh**
  (`RefreshReadSnapshot` returns early when `Pager.IsMemdb`): the cache is the
  database.

## Key types

| Type | File | Role |
|------|------|------|
| `BTree` | `BTree.cs` et al. | Per-connection handle; open, meta, transactions, checkpoint, integrity check |
| `BtShared` | `BTreeTypes.cs` | Pager, page 1, page size/usable size, local limits, `NPage`, cursor list, schema |
| `MemPage` | `BTreeTypes.cs` | Parsed view of one page (`Data` aliases `PgHdr.Data`); cached on `PgHdr.BtPageHelper` |
| `BtCursor` | `BTreeTypes.cs` | Path stack `ApPage`/`AiIdx`, current page/index, cached cell info |
| `CellInfo` | `BTreeTypes.cs` | Parsed cell: key, payload size, local size, cell size |
| `KeyInfo` | `BTreeTypes.cs` | Index comparison; `Comparer` delegate compares encoded records |
| `BtCursorPool` | `BTreeTypes.cs` | Per-owner cursor object pool (capacity 64), not thread-safe |
| `Bitvec` | `Bitvec.cs` | Sparse page bitmap used by the pager (`_pInJournal`, `PagerSavepoint.InSavepoint`) |
| `RowSet` | `RowSet.cs` | Sorted, deduplicated rowid list used by execution RowSet opcodes |

## Flow

**Open.** `BTree.Open` maps flags to pager open flags (`OpenFlags.Memory`, or
`ReadWrite|Create|MainDb`), calls `Pager.Open`, and sets
`BtSharedFlags.NoWal` for memory/no-journal databases. Page 1 is parsed lazily
by `LockBtree`, which validates the magic, reads page/usable size and
`NPage` (header value, raised to the pager page count if larger), and computes
local limits. On an empty file the first write transaction calls
`InitDatabasePage` (see [file-format.md](file-format.md)).

**Transactions** (`BTree.Transactions.cs`). `BeginTrans(wrflag)` refreshes the
read snapshot (unless `AcquireStatementSnapshot` already did), takes the pager
shared lock, and for writes calls `Pager.Begin` and then
`RefreshReadSnapshot(forceCacheReload: true)` unless the connection was marked
cache-safe by `DatabaseEnvironment.Attach` (`PrepareWriterBegin`). `Commit` =
`CommitPhaseOne` + `CommitPhaseTwo`. `Rollback` trips cursors; for memory DBs
it also drops page 1 and re-reads the page count. Savepoints forward to the
pager. `SetJournalMode(WAL)` commits an empty write transaction then
`Pager.OpenWal`; leaving WAL ends a statement read snapshot, trips cursors,
calls `Pager.LeaveWal` (checkpoint and delete `-wal`, see [wal.md](wal.md)),
then drops page 1 and clears the cache.

**Seek / scan.** `TableMoveto`, `BlobMoveto`, `TableSeekLowerBound`,
`BlobSeekLowerBound`, `First`, `Last`, `Next`, `Previous`. Page access goes
through `GetPage` -> `Pager.Get` -> `ParsePage`. `Payload` copies local bytes and
follows the overflow chain.

**Insert** (`BtCursorExt.Insert`). Repositions if `HasStalePageMetadata`;
seeks unless told to use the current position; marks the leaf writable; tries
in-place overwrite when sizes match and no overflow is involved; otherwise
drops the old cell (freeing its overflow chain), builds the new cell
(`BuildCellInto`, writing overflow pages first), and inserts. If the page is
full (`ResultCode.Full`) it calls `BalanceAndInsert`.
After a split a table cursor seeks back to the row it stored
(`ReturnToInsertedRow`), because an `UPDATE` scan calls `Next` on the same cursor.
Without it the scan ended at the first split and the other rows kept their old
values (`LargeTableUpdateDifferentialTests`).

**Balance** (`BTreeBalance.cs`). Not SQLite's three-sibling balance: a full
page is split into two. If the full page is the root, `GrowRoot` first copies
the root into a new child and turns the root into an interior page pointing at
it. `SplitAndInsert` collects all cells plus the new one, chooses a split
(`ChooseLeafSplit`: append at end keeps the old page full and starts a new
right page; insert at index 0 is symmetric; otherwise split by encoded bytes),
rewrites the left page in place, writes the right sibling to a newly
allocated page, and inserts a divider into the parent. For leaves the divider
key is the first key of the right page; for interior splits the last left
cell is promoted. Parent overflow recurses through `SplitAndInsertInterior`,
which promotes the cell that balances the encoded bytes (`ChooseInteriorSplit`);
a split by cell count overflowed one half when index keys differ in length.
When a table row fits next to neither its left nor its right neighbours
(`FitsAfterSplit`), the page is split at that position first and the built cell
is inserted afterwards (`InsertAfterSplit`), so overflow pages are written once
(`BTreeUnevenSplitTests`).
The end rules exist because sequential rowid and index builds are append-heavy
(a half split would leave every old page permanently half empty, in either
direction); the byte rule exists because records vary in size, so count-based
halves can be badly unbalanced or fail to fit one side.

**Delete.** `BtCursorExt.Delete` frees the cell's overflow chain, drops the
cell into the freeblock chain, and if a non-root leaf becomes empty calls
`ReclaimEmptyLeaf`, which removes the separator from the parent, frees the
leaf, cascades up through childless parents, and may `TryCollapseRoot` (copy
the only child back into the root when it fits). Underfull non-empty pages are
not merged.

**Drop/clear.** `BTree.TreeRelease.cs`. `ClearTable` walks the tree, frees every
overflow chain and every page except the root, and leaves the root as an empty
leaf. `DropTable` also frees the root; it returns `Locked` while a cursor of this
connection is open on that root ("database table is locked"), because freed pages
are zeroed. `ExecuteDestroy`/`ExecuteClear` forget the caches keyed by root page
(`ForgetTree`), since a later `CREATE TABLE` may get the same page. An interior
split moves the promoted cell with its overflow chain instead of rebuilding it.

**Integrity check.** `BTree.IntegrityCheck(roots, ...)` walks each root,
checking page range, depth, double references, header/cell-pointer bounds,
content start, strictly increasing integer keys within a page (the first key
on a page is not compared, so `long.MinValue` is valid), child pointers and
overflow chains. It does not verify the freelist or that every page is reachable.

## Process-wide state

None in this folder. `BtCursorPool` instances are owned by execution objects
(`Execution/Core/VdbeTypes.cs`). `BtShared.Mutex` exists but is per handle.

## Tests

`tests/SatsaviDB.Tests/Storage/`: `BTreeIntegrityCheckTests`, `BTreeDividerSeekTests`,
`BTreeSeekTests`, `BlobKeyBTreeTests`, `BulkInsertTests`,
`CompositeIndexAndBatchSeekTests`, `FreeSpaceReclamationTests`,
`LargeRecordOverflowTests`, `MemoryDatabaseStorageTests`,
`ProductionStorageTests`, `VarIntRoundTripTests` (boundary rowids and keys). Corruption handling:
`tests/SatsaviDB.Tests/Durability/SchemaCorruptionTests.cs`.

## How to change it

- Any new mutating path must call `Pager.Write(page.DbPage)` before modifying
  `page.Data`, and must reset `cur.HasCachedCellInfo`.
- Moving a cursor to another page must reset it too. The cache reuses page objects, so "same `MemPage`, same cell
  number" does not mean "same cell" (`FullPageCacheTransactionTests`).
- Cell or page-header layout changes are file-format changes: follow
  [file-format.md](file-format.md) "How to change it".
- Run the storage tests above, `tools/durability-gate.ps1` (crash points cover
  pages written by balance), and `PRAGMA integrity_check` based tests.

## Known issues and risks

- Files written before ADR-0002 that hold a negative or `>= 2^56` rowid keep
  the old, wrongly encoded 9-byte varints; they decode to a different rowid
  and are not repaired on open ([ADR-0002](../../adr/0002-sqlite-nine-byte-varint.md)).
- `IntegrityChecker` never walks the freelist, so leaked pages and freelist
  cycles are not detected.
- Split policy never merges underfull pages, so delete-heavy workloads leave
  sparse pages until the leaf becomes completely empty.
