# Schema model

**Purpose.** The per-connection, in-memory catalog the compiler reads and
the DDL compilers write: tables (including views and virtual tables),
columns, foreign keys, CHECK expressions, indexes (with an in-memory sorted
copy of index entries and statistics) and triggers. Persistence is not
owned here: DDL programs write `satsavi_master` rows and the connection
re-reads them (`SatsaviConnection.LoadSchema`).

**Folder / namespace.** `src/SatsaviDB/Compiler/Schema/`
(`DatabaseSchema.cs`, `SchemaTypes.cs`, `IndexInfo.cs`, `SortMetadata.cs`),
namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Uses `Execution.Mem` (index keys, trigger rows),
`Infrastructure.Statistics.TableStatistics`, `FtsIndex`. Owned by
`SatsaviConnection.Schema` (one `DatabaseSchema` per connection, created by
the property initializer). Read by every compiler; mutated by
`DdlCompiler`, `TriggerCompiler`, `SatsaviConnection` (load, attach,
cross-connection refresh), `PersistentIndexStore` and the executor
(trigger row fields, `IndexInfo.Entries`).

## Invariants

- Lookups are case-insensitive (`StringComparer.OrdinalIgnoreCase` on all
  dictionaries; `TableInfo.ColumnIndex` cache likewise).
- Main-schema tables are keyed by bare name; attached tables by
  `"schema.name"` (`AddTableWithSchema`). Indexes and triggers are keyed by
  bare name only, across all schemas.
- `SchemaVersion` increments on `AddTable`, `RemoveTable`,
  `AddTableWithSchema`, `RemoveSchemaPrefix` (if anything removed),
  `MarkStorageRebased` and `ResetMainSchema`. It does not change on
  `AddIndex`, `DropIndex`, `AddTrigger` or `DropTrigger`.
  `SatsaviConnection.GetSchemaKey` uses it to rebuild the plan-cache schema
  key (table names only); index/trigger DDL relies on the command layer
  clearing the plan cache (Unverified beyond
  `SatsaviCommand.IsSchemaChangingStatement`).
- `StatisticsVersion` increments on `RefreshStatistics`,
  `MarkStatisticsLoaded`, `MarkStorageRebased`, `ResetMainSchema`; it is
  part of the plan-cache key (`SatsaviConnection.BuildPlanCacheKey`).
- `TableInfo.ColumnIndex` caches name -> index and is invalidated when the
  column count changes or `InvalidateColumnCache` is called. A rename that
  keeps the count must call `InvalidateColumnCache`
  (`DdlCompiler.CompileAlterTable` `RenameColumn` does).
- `IndexInfo.Entries` is a sorted in-memory copy of index keys plus rowid.
  `MarkStorageStale` clears it and the exact-key caches; the connection
  reloads it via `EnsurePersistentIndexCurrent` ->
  `PersistentIndexStore.Load`. Exact-key caches
  (`EnsureExactIntKeyPositions`) are rebuilt when `Entries.Count` or the key
  width changes.
- `IndexInfo.CompareMemVal` orders NULL < numbers < text < blob; text and
  blob compare bytewise (no collation).
- `TriggersForTable` filters by event and timing, and for UPDATE triggers
  with `UPDATE OF cols` by intersection with the updated columns.

## Key types

| Type | File | Role |
|---|---|---|
| `DatabaseSchema` | `Schema/DatabaseSchema.cs` | Catalog, versions, statistics refresh, trigger lookup, trigger row state |
| `TableInfo` | `Schema/SchemaTypes.cs` | Table/view/virtual table: columns, FKs, CHECKs, `ViewSql`, `RootPage`, `WithoutRowid`, `IsStrict`, `PkColumnIndex`, FTS/R-tree payloads, `Statistics` |
| `ColumnInfo` | `Schema/SchemaTypes.cs` | Name, type, NOT NULL, PK, collation, default, generated |
| `ForeignKeyInfo` | `Schema/SchemaTypes.cs` | One local column -> parent column, actions, deferrable flags |
| `IndexInfo` | `Schema/IndexInfo.cs` | Index definition (`Columns`, `ColumnIndexes`, `Descending`, `ColumnExprs`, `WhereExpr`), in-memory `Entries`, binary searches (`FindFirstGE`, `FindFirstGT`, `FindExact`, `TryFindExactIntKey*`) |
| `IndexStatistics` | `Schema/IndexInfo.cs` | Row count and distinct-prefix counts; `AverageRowsPerPrefix` |
| `IndexEntry` | `Schema/SchemaTypes.cs` | `Mem[] Keys` + rowid |
| `TriggerInfo` | `Schema/SchemaTypes.cs` | Trigger definition with parsed body statements |
| `RTreeIndex` | `Schema/SchemaTypes.cs` | In-memory R-tree emulation (dictionary + linear `QueryRange`) |
| `SortMetadata` | `Schema/SortMetadata.cs` | Per-sorter hints stored in `Vdbe.SortMetadata` by Planning |

## Flow

- Open: `SatsaviConnection.LoadSchema` reads `satsavi_master`, handles only
  `table` and `index` rows (`SatsaviConnection.cs`), parses each `CREATE`
  with `Parser` (or a simple fast path) and calls `AddTable`/`AddIndex`.
- DDL: `DdlCompiler` and `TriggerCompiler` mutate the schema while
  compiling, then emit the program that writes `satsavi_master` (see
  statements.md).
- Cross-connection change: `SatsaviConnection.SchemaCoordination` calls
  `ResetMainSchema` (drops main tables, their indexes and triggers), clears
  the plan cache, then `LoadSchema` and `LoadPersistedStatistics`.
- ANALYZE / statistics: `SatsaviConnection.RefreshIndexStatistics` loads
  every persistent index, then `DatabaseSchema.RefreshStatistics` recomputes
  `IndexStatistics` from `Entries` and bumps `StatisticsVersion`.
- Triggers: `VdbeExecutor.SubqueryOps` sets `TriggerTableInfo`,
  `TriggerNewRow`, `TriggerOldRow` while compiling and running a trigger
  body, then clears them; `ExprCompiler` reads them to inline `NEW.x` /
  `OLD.x` as literals, and `SatsaviConnection.Preparation` skips the plan
  cache while they are set.

## Process-wide state

None static. All state hangs off the connection's `DatabaseSchema`.
Cross-connection effects come only through the database file (schema
cookie). Within one connection, `TriggerNewRow`/`TriggerOldRow`/
`TriggerTableInfo` are ambient mutable state on the schema object; nested
or re-entrant compilation during a trigger sees them (by design for
`NEW`/`OLD`). `FtsIndex` and `RTreeIndex` contents live only in this
connection's `TableInfo` (see virtual-tables.md).

## Tests

`tests/SatsaviDB.Tests/Compiler/DatabaseSchemaTriggerLookupTests.cs`;
`tests/SatsaviDB.Tests/Sql/DdlTests.cs`, `AnalyzeCommandTests.cs`;
index structures in `tests/SatsaviDB.Tests/Storage/`; cross-connection
schema refresh in `tests/SatsaviDB.Tests/Concurrency/`.

## How to change it

- New per-table property: add the field to `TableInfo`, set it in both
  `DdlCompiler.CompileCreateTable` and `SatsaviConnection.ParseCreateTable`
  (and `TryParseSimpleCreateTable`), and add a reopen test. Today the two
  paths differ (see below).
- Anything that changes which plans are valid must bump `SchemaVersion` or
  `StatisticsVersion`, or clear the plan cache explicitly.

## Known issues and risks

- `FindTable(name, schema)` returns the main table first whenever one with
  that bare name exists, even when `schema` names an attached database
  (`_tables.TryGetValue(name)` runs before the qualified lookup).
- `RemoveTable(name, schema)` and `TriggerExists`/`DropTrigger` ignore the
  `schema` argument; index and trigger names are global across attached
  databases.
- `DdlCompiler.CompileCreateTable` never copies `CreateTableStmt.WithoutRowId`
  into `TableInfo.WithoutRowid` (only `SatsaviConnection.ParseCreateTable`
  does), so a `WITHOUT ROWID` table behaves as a rowid table until reopen.
  Observed in the same session: `SELECT rowid` works (returns 0) and a
  second insert with the same text PRIMARY KEY silently replaced the row.
- `AddTrigger` appends to `_triggersByTable` even when the name already
  exists, while `_triggers[name]` is overwritten; a re-created trigger name
  fires once per definition. `DropTrigger` then removes only the latest
  object from the list.
- `DropIndex` does not clear `IndexInfo` state, and `DROP TABLE` does not
  remove the table's indexes (`DdlCompiler.CompileDropTable` calls only
  `RemoveTable`). Observed: after `DROP TABLE t` and re-creating `t`,
  `CREATE INDEX ta ON t(a)` succeeds again and `PRAGMA index_list(t)`
  lists `ta` twice.
- `RTreeIndex.QueryRange` is a linear scan over a dictionary.
