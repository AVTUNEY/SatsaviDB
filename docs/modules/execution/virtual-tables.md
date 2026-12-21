# Virtual tables and table-valued functions

**Purpose.** Run-time support for the built-in virtual sources: `json_each` / `json_tree` (and `jsonb_*`), `generate_series`, `pragma_table_info` / `pragma_table_xinfo`, FTS5 tables, `fts5vocab` tables and R-tree tables. There is no pluggable virtual-table module API: the `V*` opcodes are no-ops.
**Folder / namespace.** `Execution/VirtualTables/*` (`VdbeExecutor.TableFunctionOps.cs`, `VdbeExecutor.VirtualTableOps.cs`, `VdbeExecutor.JsonOps.cs`, `JsonTableCursorState`). Namespace `SatsaviDB.Execution`.
**Depends on / used by.** `System.Text.Json` (`JsonDocument`, `Utf8JsonReader`), schema objects `TableInfo.FtsIndex` (`FtsIndex`), `TableInfo.RTreeIndex` (`RTreeIndex`), `DatabaseSchema`, the content-table cache (`SatsaviConnection.EnsureVirtualTableCurrent`), `SatsaviConnection` FTS match cache (`TryGetCachedFtsMatch`, `CacheFtsMatch`, `LastFtsRowid`). Cursor plumbing is shared with [cursors.md](cursors.md).

## Opcodes
| Opcode | Handler | Effect |
|---|---|---|
| `JsonEachOpen` | `ExecuteJsonEachOpen` | Opens `JsonTableCursorState` on cursor `P1` with JSON in register `P2`, arg count `P3`; tree mode when `P4.Z` ends with `_tree` |
| `TvfOpen` (function name in `P4.Z`) | `ExecuteTableFunctionOpen` | JSON functions as above; otherwise materialises rows into the cursor's ephemeral row list: `pragma_table_info`/`xinfo` (columns of a `main` table), `generate_series(start, stop, step)` (step 0 becomes 1) |
| `CreateVirtualTable` | `ExecuteCreateVirtualTable`; `P4.Z` holds table name, module name and module arguments separated by triple pipes | Adds an in-memory FTS5, fts5vocab or R-tree table to `connection.Schema` if no table of that name exists |
| `RTreeFilter` | `ExecuteRTreeFilter` | Fills `RTreeMatchRowids` (pooled list) with entries whose boxes overlap the `P2`-dimensional bounds in registers `P3...`, in ascending id order |
| `FtsScan` | `ExecuteFtsScan` | Runs `FtsIndex.Match(query)` (or the connection's cached match for the same table and UTF-8 query) and stores the rowid set in `FtsMatchRows` |
| `VOpen`, `VFilter`, `VNext`, `VColumn`, `VUpdate`, `VCreate`, `VDestroy`, `VBegin`, `VCheck`, `VInitIn`, `VRename` | `ExecuteVirtualTableMarker` | No-op |
| `FtsInsert`, `FtsDelete`, `RTreeInsert`, `RTreeDelete`, `RTreeScan` | none | Marked Unsupported in `OpcodeCatalog`; programs using them fail validation |

`Count` (`ReadCount`) answers FTS5 cursors from `FtsMatchRows` or `FtsIndex.Docs`, fts5vocab cursors from `Fts5VocabRows` and unfiltered R-tree cursors from `RTreeTable.Entries`.

`Insert` and `Delete` on an FTS5 or R-tree cursor (`DmlOps`) first write the content table (`WriteVirtualTableContent`, into the B-tree of the content table's database), then the in-memory index. `NotFound`, `NotExists` and `NewRowid` answer R-tree cursors from `RTreeIndex` (`SeekRTreeRow`, `TryGetUnusedRowid`); `SeekGE`, `SeekGT` and `SeekRowid` do not support them, so the planner must not emit those.

Cursors over FTS5, fts5vocab and R-tree tables are opened by `OpenRead` (`ExecuteBtreeCursorOpen`), which looks the table up by its key (`name` or `schema.name`, `DatabaseSchema.FindTableByKey`) in `connection.Schema` after joining that database's transaction (`ResolveCursorBtree`), and sets `FtsTable`, `Fts5VocabRows` (`FtsIndex.GetSortedVocab()`) or `RTreeTable` instead of opening a B-tree cursor. `Rewind` / `Next` / `Column` then iterate `FtsMatchRows` or `FtsTable.Docs`, `Fts5VocabRows`, `RTreeMatchRowids` or `RTreeIndex.EnumerateRowids` (`Rewind` starts a new enumeration, so inner join loops rescan) (see `CursorScanOps`, `ColumnOps`).

## JSON cursors
`JsonTableCursorState` (stored in `VdbeCursor.PVCur`, `IDisposable`) is owned by the statement cursor. Its current `JsonElement` is valid only while the `JsonDocument` it owns stays open:
- `TryOpen(byte[], length, basePath, isTree)` first tries a streaming fast path (`TryInitializeStreamingArray`) for non-tree calls with a simple `$.name` path pointing at an array; otherwise it parses a `JsonDocument` (`Initialize`, `NavigateJsonPath`).
- Iteration: `Rewind`, `MoveNext` (depth-first stack of `Frame`s for `json_tree`), `CountRows`.
- The parsed text is a copy rented from `ArrayPool<byte>.Shared` (`RentParsedText`; returned by `CloseDocument`), so `JsonMarshal.GetRawUtf8Value` gives each value's offset in it. Reading `id` or `parent` builds `JsonbLayout` once per open: it scans the text (or, for JSON5 input, the original text, `KeepLayoutText`) and maps each value's start offset to its JSONB offset. Queries that never read these columns do not build it.
- Columns (`VdbeExecutor.ReadJsonTableColumn`, `JsonOps.cs`): 0 key (array index or name), 1 value, 2 type (`JsonTypeName`), 3 atom, 4 id, 5 parent (NULL for 0), 6 fullkey, 7 path; anything else NULL. Returns NULL for all columns when `HasCurrent` is false.
- `CloseDocument` disposes the `JsonDocument` and clears stream state; called from `VdbeCursor.ReleaseEphemeralRows`. `Dispose` also clears a small per-cursor string cache.

## Invariants
- JSON and table-function cursors are flagged `IsEphemeral = true` so ephemeral-row code paths and `NotExists` by index work; rowids are `index + 1`.
- `ExecuteTableFunctionOpen` disposes any previous `PVCur` and resets the materialised rows before refilling (`ResetMaterializedTableCursor`).
- `pragma_table_info` rows use `StringMem` (process-wide `s_utf8Cache` arrays, `Static`) and are serialised into ephemeral records, so the cached arrays are not handed to registers.

## Process-wide state
- `VdbeExecutor.s_utf8Cache` (via `StringMem`) is process-wide and unbounded; filled with column and type names here.
- FTS match results are cached per connection (`SatsaviConnection.CacheFtsMatch`; outside this folder). Invalidation: `SatsaviConnection.InvalidateFtsCaches` is called from `SatsaviCommand.InvalidateCachesAfterExecution` for INSERT/UPDATE/DELETE command text.
- FTS / R-tree data lives in `DatabaseSchema` objects (`TableInfo.FtsIndex`, `RTreeIndex`) owned by the connection's schema; both are caches of the content table (compiler/virtual-tables.md, ADR-0030). Nothing is shared between connections.

## Tests
`tests/SatsaviDB.Tests/Sql/VirtualTableTests.cs`, `tests/SatsaviDB.Tests/Sql/JsonStreamingCursorTests.cs`, `tests/SatsaviDB.Tests/Sql/CoreGapProbeTests.cs`, `tests/SatsaviDB.Tests/Sql/RTreeDmlDifferentialTests.cs`, `tests/SatsaviDB.Tests/Durability/RTreePersistenceTests.cs`.

## How to change it
- New table-valued function: add a branch in `ExecuteTableFunctionOpen` that fills `cursor.EphRows` with serialised records (`AddSerializedEphRow`), or give it a dedicated `PVCur` state object implementing `IDisposable`, handled in `ExecuteRewind`, `ExecuteNext` and `ExecuteColumn`.
- New virtual-table module: there is no dispatch for `VOpen`/`VFilter`/`VColumn`; wiring one requires real handlers for those opcodes and removing them from `ExecuteVirtualTableMarker`.

## Known issues and risks
1. **Streaming JSON keeps a reference to the register buffer.** `JsonTableCursorState.TryInitializeStreamingArray` stores `_streamJson = utf8Json`, the argument register's `Z`, without copying, and reads it lazily during `MoveNext`. If that register is rewritten in place or its `Dyn` buffer is returned to `ArrayPool<byte>.Shared` before iteration ends, the cursor reads bytes it does not own. Unverified by repro.
2. `generate_series` materialises every value up front into ephemeral records; there is no upper bound other than the memory budget, and `value += step` can overflow `long` (loop condition `value <= stop` then never terminates for `stop` near `long.MaxValue`). Unverified by repro.
3. `ExecuteRTreeFilter` scans all `RTreeTable.Entries` linearly per filter.
4. `ExecuteCreateVirtualTable` returns silently for unknown modules.
