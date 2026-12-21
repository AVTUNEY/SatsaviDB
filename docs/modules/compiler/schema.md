# Schema model

**Purpose.** The per-connection, in-memory catalog the compiler reads and
the DDL compilers write: tables (including views and virtual tables),
columns, foreign keys, CHECK expressions, indexes (with an in-memory sorted
copy of index entries and statistics) and triggers. Persistence is not
owned here: DDL programs write `satsavi_master` rows and the connection
re-reads them (`SatsaviConnection.LoadSchema`).

**Folder / namespace.** `src/SatsaviDB/Compiler/Schema/`
(`DatabaseSchema.cs`, `SchemaTypes.cs`, `IndexInfo.cs`, `SortMetadata.cs`,
`SchemaObjectFactory.cs`, `SchemaSqlRewriter.cs`), namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Uses `Execution.Mem` (index keys, trigger rows),
`Infrastructure.Statistics.TableStatistics`, `FtsIndex`. Owned by
`SatsaviConnection.Schema` (one `DatabaseSchema` per connection, created by
the property initializer). Read by every compiler; mutated by
`DdlCompiler`, `TriggerCompiler`, `SatsaviConnection` (load, attach,
cross-connection refresh), `PersistentIndexStore` and the executor
(trigger row fields, `IndexInfo.Entries`).

## Invariants

- Names are stored as written in CREATE (`TableInfo.Name`, `ColumnInfo.Name`, the catalog `name`/`tbl_name`)
  and lookups fold ASCII letters only, like SQLite's `sqlite3StrICmp`: every dictionary, set and name
  comparison uses `SqlIdentifier.Comparer`/`SqlIdentifier.Equals` (`Infrastructure/Common/SqlIdentifier.cs`,
  ADR-0029), so `Ä` and `ä` are different names and `K` never matches the Kelvin sign. `IndexInfo.Columns`
  holds the table's declared column spelling (`PRAGMA index_info`, UNIQUE messages), and constraint
  messages name the table by `TableInfo.Name`, not by the statement's spelling.
- Files written by older builds hold lower-cased `name`/`tbl_name` catalog values (and lower-cased
  `satsavi_sequence` names) beside `sql` text as written. They load unchanged: objects take the spelling of
  the `sql` text, `CatalogName` keeps the stored value, catalog rows are matched on it and never rewritten.
  The AUTOINCREMENT counter is read under ASCII case folding and the largest matching `seq` wins
  (`AutoincrementSequence.EmitLoad`, called with `CatalogWriter.NameOf`), because older builds could leave
  a lower-cased row from the creating session and a second row in the declared spelling written after a
  reopen (`Sql/IdentifierCaseDifferentialTests.LowerCasedCatalogRowsFromOlderBuilds_KeepWorking`).
- Every object lives in one schema namespace. Keys are `DatabaseSchema.QualifiedKey(schema, name)`: the
  bare name in `main`, `"schema.name"` elsewhere. Tables: `KeyOf(table)` from `TableInfo.Schema`/`Name`.
  Indexes: `IndexInfo.Name` **is the key** (`IndexInfo.AssignName`; for non-main indexes `CatalogName`
  holds the bare SQL name), so planner code that round-trips index names through `FindIndex(name)` stays
  correct; display and catalog writes use `CatalogWriter.NameOf`. Triggers: keyed by
  `(TriggerInfo.Schema, Name)`, listed per table by `(TableSchema, Table)`. `IndexesForTable`,
  `TriggersOnTable`, `TriggersForTable` and `HasTriggerForTable` take the `TableInfo` (string overloads of
  the last two take a table key), so a lookup can never mix `main.x` and `aux.x`.
- Schemas other than `main` must be registered (`RegisterSchema(name, file)` by
  `SatsaviConnection.AttachDatabase` and `CreateTempDatabase`; `UnregisterSchema` drops every object of the
  schema). `temp` is registered on first use through `EnsureTempSchema`, which calls the static
  `DatabaseSchema.TempSchemaFactory` with the schema's `TempSchemaOwner` (its connection). `CanonicalSchema` throws "unknown database X" for
  an unregistered name; DDL compilers call it before emitting anything.
- Views and triggers resolve unqualified names inside their own schema (main included), as SQLite fixes
  them: `SchemaQualifier.Qualify` sets the schema on every unqualified table reference of a view body
  (`SchemaObjectFactory.CreateTable`, before `ViewSql` is serialized) and of a trigger's WHEN and body
  (`SchemaObjectFactory.CreateTrigger`). CTE names are left alone. The catalog text is not changed.
- Unqualified names in a statement search temp, then main, then attached schemas in attach order
  (`DatabaseSchema.SearchOrder`, `SearchSchemaOf`, `SearchSchemaOfIndex`, `SearchSchemaOfTrigger`).
  An unqualified `satsavi_master` skips temp (whose catalog is `satsavi_temp_master` or `temp.satsavi_master`),
  as in SQLite; it used to resolve to the temp catalog whenever a temp schema existed.
  `SchemaQualifier.ResolveSearchOrder`, run by `SqlStatementCompiler.Compile` before `NameResolver`,
  writes the found schema into the AST (FROM items, DML targets, DROP/ALTER/REINDEX targets, table and
  index PRAGMAs) when it is not main, so every later `FindTable(name, SchemaName ?? "main")` call sees it.
  CREATE TABLE/INDEX/TRIGGER/VIEW without a schema stay in main, as SQLite. It runs only when a schema
  is attached or the statement has a `schema.table.column` reference (`Statement.HasSchemaQualifiedColumns`).
- `schema.table.column` (`Expr.SchemaName`) is bound by the same pass to the FROM item of that table in
  that schema, innermost scope first; when one FROM clause holds two tables with the same name in
  different schemas, both get the synthetic alias `schema.table` so `aux.x.v` and `main.x.v` stay apart.
  A reference to a table that is not in scope fails with "no such column: s.t.c".
- Catalog SQL never carries a schema qualifier (`SchemaSqlRewriter.CatalogStatementText` strips any
  `schema.` prefix), so an attached file opened directly as `main` reads its own objects.
- `SchemaVersion` increments on `AddTable`, `RemoveTable`,
  `AddTableWithSchema`, `RemoveSchemaPrefix` (if anything removed),
  `RenameTable`, `ReplaceTable`, `MarkStorageRebased` and `ResetMainSchema`. It does not change on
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
  RENAME COLUMN changes only names in views and triggers that the name resolver binds to the renamed table
  (`NameResolver.FindColumnUses`, `Expr.Position`) plus the write targets found by `SchemaSqlRewriter.AddWriteTargets`
  (INSERT column lists, SET, ON CONFLICT, UPDATE OF). Like SQLite, it does not refuse a rename that breaks a view
  reading the column through another view or a derived table.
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
- One builder per object kind: `SchemaObjectFactory.CreateTable` (tables and
  views; STRICT type check throws before anything is built),
  `CreateAutoIndexes`, `CreateTrigger`, `CreateVirtualTable`. DDL compilers and
  `SatsaviConnection.LoadSchema` both use them, so an object looks the same in
  the creating session and after reopen.
- `TableInfo.Sql`, `IndexInfo.Sql`, `TriggerInfo.Sql` hold the exact text of
  the object's catalog row (`null` for autoindexes).
  `CatalogName` is set when the catalog `name` differs from the parsed name
  (case); catalog row updates and deletes match on `CatalogWriter.NameOf`.
- UNIQUE column and table constraints, and every PRIMARY KEY that is not the
  rowid alias (`SchemaObjectFactory.NeedsPrimaryKeyIndex`: TEXT, composite,
  table-constraint and WITHOUT ROWID keys), are in-memory `IndexInfo`s with
  `IsAutoIndex = true` and `RootPage = 0` (`CreateAutoIndexes`; the key index
  comes first, has `IsPrimaryKey = true` so a duplicate fails with code 1555, and
  an identical UNIQUE constraint is folded into it). They are not stored;
  `LoadSchema` recreates them from the table definition and rebuilds their
  entries with a table scan (`LoadTableRow` skips the simple-table fast path
  for such tables). They cannot be dropped with DROP INDEX. Files written by
  builds that had no key index may hold duplicate keys: they open unchanged and
  `PRAGMA integrity_check` reports `non-unique entry in index <name>`.
- The rowid alias is the column with `ColumnInfo.IsRowidAlias`
  (`SchemaObjectFactory.RowidAliasColumn`, `QueryPlanningHelpers.IsIntegerPrimaryKey`), set once when the
  table is built from `TableInfo.RowidRule` (ADR-0022). `IntegerPrimaryKey` (tables with a
  `satsavi_rowid_rule` catalog row): SQLite's rule, a column-level `PRIMARY KEY` of type exactly `INTEGER`
  without `DESC`, or a one-column `PRIMARY KEY(a)` constraint on an `INTEGER` column. `LegacyIntegerPrefix`
  (every other table, WITHOUT ROWID tables included): the first column-level `PRIMARY KEY`
  whose type starts with `INT`. New tables in any schema (main, attached, TEMP) get the marker, in their own
  schema's catalog, only when the two rules disagree (`RowidRuleForNewTable`). For the alias the rowid is authoritative; records that disagree are reported by
  `PRAGMA integrity_check` (update.md).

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
| `RTreeIndex` | `Schema/SchemaTypes.cs` | In-memory cache of an R-tree table (dictionary, linear range filter) |
| `SortMetadata` | `Schema/SortMetadata.cs` | Per-sorter hints stored in `Vdbe.SortMetadata` by Planning |

## Flow

- Open: `SatsaviConnection.LoadSchema` (`SatsaviConnection.SchemaLoad.cs`)
  reads every `satsavi_master` row, then loads in passes: tables (plain and
  `CREATE VIRTUAL`), indexes, autoindexes, views, triggers. Unknown row types
  are ignored. Malformed table, index, virtual-table and trigger rows fail the
  open with `Corrupt`; a view row whose SQL does not parse is skipped, as
  older builds ignored all view rows (see api.md).
- DDL: `DdlCompiler`, `TriggerCompiler` and `MetadataCompiler` validate
  first, build the new objects, emit the program that writes
  `satsavi_master`, and mutate the schema as the last compile step (see
  statements.md).
- Cross-connection change: `SatsaviConnection.SchemaCoordination` calls
  `ResetMainSchema` (drops main tables, their indexes and triggers), clears
  the plan cache, then `LoadSchema` and `LoadPersistedStatistics`.
- ANALYZE / statistics: `SatsaviConnection.RefreshIndexStatistics(schema)` loads
  every persistent index of that database, then `DatabaseSchema.RefreshStatistics(schema)` recomputes
  its `IndexStatistics` from `Entries` and bumps `StatisticsVersion`.
- Triggers: `VdbeExecutor.SubqueryOps` sets `TriggerTableInfo`,
  `TriggerNewRow`, `TriggerOldRow` while compiling and running a trigger
  body, then clears them; `ExprCompiler` reads them to inline `NEW.x` /
  `OLD.x` as literals, and `SatsaviConnection.Preparation` skips the plan
  cache while they are set.

## Process-wide state

`DatabaseSchema.TempSchemaFactory`: one stateless static delegate (set once by the `SatsaviConnection`
constructor to `CreateTempDatabaseFor`); it holds no data and acts only on the owner passed to it.
Everything else hangs off the connection's `DatabaseSchema`.
Cross-connection effects come only through the database file (schema
cookie). Within one connection, `TriggerNewRow`/`TriggerOldRow`/
`TriggerTableInfo` are ambient mutable state on the schema object; nested
or re-entrant compilation during a trigger sees them (by design for
`NEW`/`OLD`). `FtsIndex` and `RTreeIndex` are per-connection caches of the
table named by `TableInfo.ContentTable` (see virtual-tables.md).

## Tests

`tests/SatsaviDB.Tests/Compiler/DatabaseSchemaTriggerLookupTests.cs`;
per-schema namespaces and attached DDL in `Sql/AttachedSchemaObjectTests.cs`;
`tests/SatsaviDB.Tests/Sql/DdlTests.cs`,
`SchemaDdlErrorTests.cs`; reopen and second-connection visibility in
`tests/SatsaviDB.Tests/Durability/SchemaPersistenceTests.cs`;
index structures in `tests/SatsaviDB.Tests/Storage/`; cross-connection
schema refresh in `tests/SatsaviDB.Tests/Concurrency/`.

## How to change it

- Code that builds a `TableInfo` by hand must set `IsRowidAlias` (or call
  `SchemaObjectFactory.MarkLegacyRowidAlias`); the type name alone no longer makes a column the alias.
- New per-table property: add the field to `TableInfo`, set it in
  `SchemaObjectFactory.CreateTable` (and `TryParseSimpleCreateTable` if the
  fast path can see it, otherwise make the fast path reject that syntax), and
  add a reopen test in `Durability/SchemaPersistenceTests.cs`.
- Anything that changes which plans are valid must bump `SchemaVersion` or
  `StatisticsVersion`, or clear the plan cache explicitly.

## Known issues and risks

- `FindTable(name, schema)` looks only in the named schema (`main`, null or empty mean main); search
  order is applied before compilation (above). A subquery whose FROM item shadows an outer alias binds
  `alias.col` to the inner table, as in SQLite (`Sql/SubqueryScopeDifferentialTests.cs`).
- UNIQUE autoindexes have no catalog row (SQLite stores `sqlite_autoindex_*` rows), so
  `PRAGMA index_list` (names, origin `c` instead of `u`/`pk`) and catalog queries differ from SQLite for
  UNIQUE tables in every schema. Persisting them needs a schema format gate, because older builds skip
  NULL-`sql` catalog rows and would leave persisted b-trees stale: ADR-0028 (proposed).
- `AddTrigger` does not check for duplicates; `TriggerCompiler` and
  `LoadSchema` reject a duplicate name before calling it.
- Opening a file rescans every table that has a UNIQUE constraint or a
  non-alias PRIMARY KEY to rebuild its autoindex, and a cross-connection schema
  reload repeats that scan; the whole key set is held in memory.
- WITHOUT ROWID tables are stored as rowid tables: the key is enforced by the
  autoindex and rows get ordinary rowids, so `SELECT *` without ORDER BY returns
  insertion order, not key order.
- `RTreeIndex.QueryRange` is a linear scan over a dictionary.
