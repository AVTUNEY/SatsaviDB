# Statement compilers (DDL, DML, PRAGMA, TCL, triggers, metadata)

**Purpose.** Generate VDBE programs for every non-SELECT statement. DDL
compilers also update the in-memory `DatabaseSchema` and write
`satsavi_master`; DML compilers handle constraints, indexes, foreign keys,
triggers, UPSERT and RETURNING.

**Folder / namespace.** `src/SatsaviDB/Compiler/Statements/`
(`DdlCompiler.cs`, `DdlCompiler.Alter.cs`, `DdlCompiler.CreateAsSelect.cs`,
`CatalogWriter.cs`,
`DmlCompiler.cs`, `DmlCompiler.Insert.cs`, `DmlCompiler.Constraints.cs`,
`DmlCompiler.Update.cs`, `DmlCompiler.UpdateRow.cs`, `DmlCompiler.Delete.cs`, `PragmaCompiler.cs`,
`TclCompiler.cs`, `TriggerCompiler.cs`, `MetadataCompiler.cs`); plus the
inline ATTACH/DETACH/VACUUM cases in `SqlStatementCompiler`.

**Depends on / used by.** Uses `ExprCompiler`, `CompileContext`,
`StatementSerializer`, `DatabaseSchema`, and helpers in Planning's
`PhysicalSelectCompiler` (`SetupDmlCtes`, `EmitReturningFromRegs`,
`CollectWhereTerms`, `SelectQueryPlan`, `ReconstructCreateTableSql`,
`ExpandResultColumns`). Constraint code (`EmitStrictTypeChecks`,
`EmitCheckConstraints`, foreign keys) lives in `DmlCompiler.Constraints.cs`.
Called by `SqlStatementCompiler.Compile`.

## Invariants

- `PRAGMA wal_checkpoint` without an argument is PASSIVE (mode 0); an unknown PRAGMA returns an empty
  result set, as in SQLite (`PragmaCompiler`).

- Object names are checked before any opcode is emitted, matching SQLite's messages
  (`DdlCompiler.EnsureTableNameAvailable`, `EnsureIndexNameAvailable`): an existing table or view in the
  same schema fails with "table X already exists" / "view X already exists" unless IF NOT EXISTS; a
  name taken by an index fails with "there is already an index named X" even with IF NOT EXISTS; CREATE
  INDEX on a table name fails with "there is already a table named X"; a duplicate index fails with
  "index X already exists" unless IF NOT EXISTS. Table lookup is schema-scoped
  (`DatabaseSchema.FindTableInSchema`); indexes are one namespace. Pinned by `SchemaNameCollisionTests`.
- Write statements start with `Opcode.Transaction` P2=1
  (`CompileCreateTable`, `CompileDropTable`, `CompileCreateIndex`,
  `CompileDropIndex`, `CompileAlterTable`, `CompileInsert`, `ANALYZE`,
  `REINDEX`); schema-changing DDL ends with `EmitSchemaCookieIncrement`
  (`ReadCookie`/`AddImm`/`SetCookie`), which is how other connections notice
  the change.
- Catalog rows are 5 columns `(type, name, tbl_name, rootpage, sql)` in
  `satsavi_master` (or `schema.satsavi_master` for attached DBs), written only
  through `CatalogWriter` (`InsertRow`, `DeleteRow`, `UpdateRow`, which
  rewrites a row in place and keeps its rowid and rootpage). `sql` is
  `SchemaSqlRewriter.CatalogStatementText(Statement.OriginalSql)` or a
  reconstruction when no source text exists. Like SQLite it is
  `CREATE [UNIQUE] [VIRTUAL] TABLE|INDEX|VIEW|TRIGGER ` followed by the source
  text from the object name on: `IF NOT EXISTS` and a `main.` qualifier are
  dropped, trailing `;` removed (an index keeps the whitespace before its `;`,
  as SQLite does). Text with `TEMP` or another schema qualifier falls back to
  `TrimStatementText`. Rows written by older builds keep their text and load
  unchanged. Row kinds follow
  SQLite (ADR-0005): `table` (rootpage 0 for `CREATE VIRTUAL TABLE`),
  `index`, `view` (rootpage 0), `trigger` (rootpage 0, `tbl_name` = target).
- DDL mutates `DatabaseSchema` during compilation, not execution, but only
  after every compile-time check has passed and the program is emitted
  (`CompileCreateTable`, `CompileCreateIndex`, `CompileDropTable`,
  `CompileDropIndex`, `CompileAlterTable` via `AlterPlan.SchemaChanges`,
  `TriggerCompiler.Compile`, `MetadataCompiler.Compile(CreateVirtualTableStmt)`).
- The target database of DDL comes from `DdlCompiler.CreationSchema` (CREATE: `TEMP`/`TEMPORARY` or
  `temp.` select the per-connection temp database, created on first use through
  `DatabaseSchema.EnsureTempSchema`; "temporary X name must be unqualified" for `CREATE TEMP ... main.x`;
  other names go through `DatabaseSchema.CanonicalSchema`, "unknown database X") or from the object found
  (DROP, ALTER). Catalog rows, cookies, new B-trees and destroyed pages go to that database
  (`CatalogWriter` and `SchemaRouting`, [../api/attached-databases.md](../api/attached-databases.md)).
  Temp triggers may target any database (`CreateTriggerStmt.TableSchema`, search order when unqualified);
  other triggers must be in the database of their table. `CREATE VIRTUAL TABLE temp.x` and `aux.x` put the
  definition and content table in that database (`TEMP VIRTUAL` is a syntax error, as in SQLite). Tests:
  `Sql/TempSchemaTests.cs`, `Sql/AttachedVirtualTableDifferentialTests.cs`.
- Failed or rolled-back DDL: `SqlStatementCompiler.Compile` sets
  `Vdbe.ChangesSchema` for CREATE/DROP/ALTER of tables, views, indexes,
  triggers and virtual tables. When such a program ends in an error or throws,
  `SatsaviStatement.Step` calls `SatsaviConnection.RestoreSchemaAfterFailedDdl`,
  which reloads the main schema from the (rolled back) catalog. Successful DDL inside an explicit or API
  transaction sets `_schemaChangedInTransaction`; ROLLBACK and ROLLBACK TO
  then reload the same way (`SchemaDdlErrorTests`).
- DROP TABLE/VIEW deletes the object's row plus the rows of its indexes,
  triggers and content table (FTS5, R-tree), destroys index b-trees, and removes the
  same objects from memory. DROP of a missing object, DROP VIEW on a table
  and the reverse fail with SQLite's messages (`SchemaDdlErrorTests`).
- CREATE TABLE rejects two columns with the same name in any case with
  "duplicate column name: X" (`DdlCompiler.EnsureDistinctColumnNames`). The check
  runs on the statement only, so files written by earlier builds still load.
- CTAS (`CompileCreateTableAsSelect`): the SELECT is compiled once at
  compile time only to learn its result column names (so an invalid SELECT
  fails before anything changes); column types follow SQLite (`INT`, `TEXT`,
  `REAL`, `NUM` or none, from the declared type of a column reference or a
  CAST), duplicate names get `:N`. The catalog stores the synthesized
  `CREATE TABLE t(a INT,b,...)`, as SQLite does. The program creates the
  b-tree, materialises the full SELECT (source text from `OriginalSql`) into
  an ephemeral cursor with `SubQueryEval` mode 0, and inserts the rows in
  order (`CreateTableAsSelectTests`).
- ALTER TABLE rewrites stored SQL text the way SQLite does
  (`SchemaSqlRewriter`, token based): RENAME TO renames the object and every
  reference in indexes, triggers, views and REFERENCES clauses (always
  `"quoted"`); RENAME COLUMN rewrites the column in the table, its indexes,
  REFERENCES clauses of child tables, and, in views and triggers, every name the name
  resolver binds to the table ([schema.md](schema.md)); ADD COLUMN appends the source text of the
  column definition; DROP COLUMN removes it and rewrites every row. Each
  rewritten text is parsed before anything changes; dependents are rebuilt
  from their new text.
- A failed statement is undone by the executor (statement savepoint or autocommit rollback,
  `docs/modules/execution/statement-atomicity.md`). A DML compiler may set `Vdbe.SkipsStatementJournal`
  only for a program that cannot fail after its first write (`CanSkipInsertStatementJournal`, the rowid
  UPDATE/DELETE fast paths).
- Constraint failures halt with SQLite's extended result codes (`ExtendedResultCode`): NOT NULL
  1299, CHECK 275, FOREIGN KEY 787, INTEGER PRIMARY KEY 1555, UNIQUE index 2067 (raised by
  `IdxInsert` through `VdbeExecutor.UniqueConstraintFailure`, message lists every index column, or
  `index 'name'` for an expression index), STRICT type 3091 (`TypeCheck`). A CHECK failure names the
  constraint, or its expression text as written (`TableInfo.CheckNames`, taken from the original SQL
  by `SchemaObjectFactory.UseCheckNamesFromSource` because the parser sees normalized text).
- UPDATE and DELETE fail at prepare for a missing table, for a view without a matching INSTEAD OF
  trigger (`cannot modify v because it is a view`) and for any other table without a root page; they
  used to open root page 1 and rewrite or delete `satsavi_master` rows. UPDATE on FTS5 and R-tree tables
  (`CompileVirtualTableUpdate`) collects the new rows (columns plus rowid) into ephemeral cursor 91 and
  then writes each with `Insert` at its rowid, which replaces the row; the FTS5 hidden column cannot
  be assigned. Assigning the R-tree id moves the row with the statement's conflict clause
  (`EmitRTreeRowMove`); id conflicts of INSERT and UPDATE report code 19 (`RowidConflictCode`), as SQLite.
- `satsavi_master` and `satsavi_temp_master` may not be written by INSERT, UPDATE or DELETE ("table
  satsavi_master may not be modified", `DmlCompiler.EnsureTableMayBeModified`) unless `PRAGMA writable_schema`
  is on (`DatabaseSchema.WritableSchema`; changing it clears the plan cache), and may not be indexed. DDL writes
  the catalog through `CatalogWriter` opcodes, not through these compilers.
- UPDATE: see [update.md](update.md) (rowid changes move the row, conflict clauses, two-pass loops).
- UPDATE/DELETE `LIMIT n OFFSET m` follow SQLite built with SQLITE_ENABLE_UPDATE_DELETE_LIMIT (the
  `sqlite3` CLI; the test reference library rejects the syntax): rows are counted after WHERE, the first
  `m` are skipped (`IfPos`), then `n` are changed; a negative LIMIT means no limit
  (`DmlCompiler.EmitLimitSetup` / `EmitLimitCheck`).
- DELETE through an index, a rowid range or with a subquery in WHERE evaluates the whole WHERE first and collects the
  rowids, then deletes them (`EmitRowidListDrain`), so deleted rows cannot change the answer for later rows.
- A full-scan DELETE re-seeks past the deleted rowid (`SeekGT`) instead of calling `Next` after `Delete`,
  which skipped the row after every deleted one; FTS5/R-tree cursors still use `Next`.
- The single-column UPDATE patch (`PatchRecord`) pads a record written before `ALTER TABLE ADD COLUMN`
  with NULLs up to the patched column; the compiler uses the patch only when no earlier column has a
  DEFAULT (`CanUseSingleColumnRecordPatch`), since padding would otherwise store NULL over a default.
- `satsavi_sequence` is created in the table's own database (main, temp or attached) by the first CREATE
  TABLE with AUTOINCREMENT there, kept in step by DROP TABLE and ALTER TABLE RENAME, and cannot be dropped or
  altered (`AutoincrementSequence.Find(schema, schemaName)`, ADR-0019).
- Index entries are written only through `DmlCompiler.EmitIndexEntryWrite`
  (`DmlCompiler.IndexMaintenance.cs`): the key is the table column or the
  `IndexInfo.ColumnExprs` expression evaluated on the row registers, and a
  partial index is touched only when its `WhereExpr` is true (false and NULL
  both skip, `IfNot` P3=0), for insert and delete alike. UPDATE maintains every
  index with an expression column or a `WhereExpr`, plus column indexes whose
  columns are assigned (`IndexDependsOnAnyColumn`). `CompileCreateIndex` and
  REINDEX apply the same predicate and expressions. Unique checks for a partial
  index only run for rows inside the predicate. INSERT ... SELECT and
  DEFAULT VALUES maintain indexes too; INSERT ... SELECT with a column list
  fills only omitted columns with their defaults.
- `IndexInfo.ColumnIndexes` holds -1 for an expression column; a plain
  column that does not exist fails with "no such column: X".
- DML cursor layout: target table cursor 0, index cursors `100 + i`
  (`insIdxBase`), CTE cursors from 200 (`SetupDmlCtes`), view-trigger
  ephemeral cursor 50 (`CompileDelete`/`CompileUpdate`). `SqlStatementCompiler.Compile` reserves
  `DmlCompiler.TargetCursorCount` slots before compiling INSERT, UPDATE or DELETE, so inline subqueries
  (`ExprCompiler.TryCompileExistsInline` and the scalar lookups, which take `VdbeBuilder.NextCursorSlot`)
  never reopen cursor 0 read-only; they did, and UPDATE/DELETE with such a subquery failed with
  "Delete failed: ReadOnly" or changed nothing (`Sql/SubqueryScopeDifferentialTests.cs`).
- Triggers fire through `Opcode.VCallStmt` whose P4 is
  `schema.trigger \x03 table \x01 whenSql \x02 bodySql` (FK actions omit the
  first part; P5 flags in [../execution/README.md](../execution/README.md)), built by `TriggerCompiler.EmitTriggers`
  from `StatementSerializer` output; the executor caches one command per
  encoded body (`ExecutionFrame.TriggerCommands`) and, because OLD/NEW values
  are compiled into the body as literals, discards its compiled statement
  before every row when the SQL mentions `NEW.`/`OLD.`
  (`TriggerCommandSet.ReadsRowValues`); before this a multi-row statement ran
  every row's trigger with the first row's values. `EmitTriggers` takes the label of the next row and emits
  `IfTriggerIgnoredRow` after a trigger whose body contains `RAISE(IGNORE)`.
- DML on a view (`CompileInsertIntoView`, `CompileUpdateOfView`) maps targets, value counts and SELECT sources
  like a table and runs only the INSTEAD OF triggers (`Sql/InsteadOfTriggerDifferentialTests.cs`).
- TCL: `BEGIN` -> `Transaction` (mode 0/1/2) + `AutoCommit 0`; `COMMIT` ->
  `AutoCommit 1`; `ROLLBACK` -> `AutoCommit 1,1` or `Savepoint 2 name`;
  `SAVEPOINT` -> `Savepoint 0`; `RELEASE` -> `Savepoint 1`. The `Savepoint` op calls
  `SatsaviConnection.OpenUserSavepoint` / `ReleaseUserSavepoint` / `RollbackToUserSavepoint`
  (`Api/Connection/SatsaviConnection.Savepoints.cs`), which follow SQLite: SAVEPOINT outside a transaction
  begins a deferred one (`TransactionContext.StartedBySavepoint`) and RELEASE of its outermost savepoint
  commits; ROLLBACK TO keeps the savepoint and the transaction; RELEASE releases the named savepoint and
  every later one; names match case-insensitively, the most recent first, and nest when repeated; an unknown
  name fails with "no such savepoint: X". The names live in `TransactionContext`; the pager and attached
  databases see a per-depth name (`StorageSavepointName`), so a repeated name is a new pager savepoint
  (`Sql/SavepointDifferentialTests.cs`).

## Key types

| Type | Role |
|---|---|
| `DdlCompiler` | CREATE/DROP TABLE and VIEW, CTAS, CREATE/DROP INDEX, ALTER TABLE |
| `DmlCompiler` (partial) | INSERT (VALUES, SELECT, DEFAULT VALUES, OR conflict, UPSERT, RETURNING), UPDATE (FROM, ORDER BY/LIMIT, RETURNING), DELETE (ORDER BY/LIMIT, RETURNING, rowid fast path `CanUseRowidDeleteFastPath`), INSTEAD OF triggers on views |
| `PragmaCompiler` | 75 named PRAGMA cases; unknown names return an empty result |
| `TclCompiler` | BEGIN/COMMIT/ROLLBACK/SAVEPOINT/RELEASE |
| `TriggerCompiler` | CREATE/DROP TRIGGER (catalog row + schema) and `EmitTriggers` |
| `MetadataCompiler` | ANALYZE (`Opcode.Analyze`), REINDEX, CREATE VIRTUAL TABLE (catalog rows, FTS content b-tree), stub `TableInfo` builders for subqueries and table-valued functions |
| `CatalogWriter` | VDBE snippets that insert, delete or rewrite one `satsavi_master` row; schema cookie increment |

## Flow (INSERT example)

See [insert.md](insert.md): compile-time checks, one per-row body shared by VALUES, SELECT and
DEFAULT VALUES, rowid allocation and conflict handling.

## Process-wide state

None static. Everything is per compile (`VdbeBuilder`, `CompileContext`) or
on the connection's `DatabaseSchema`.

## Tests

`tests/SatsaviDB.Tests/Sql/DdlTests.cs`, `SchemaDdlErrorTests.cs`, `DmlTests.cs`,
`InsertRegressionTests.cs`, `ConstraintTests.cs`, `UpsertTriggerTests.cs`,
`PragmaTests.cs`, `CommandLifecycleTests.cs`;
transactions in `tests/SatsaviDB.Tests/Concurrency/`; catalog format and
reopen behaviour of every DDL kind in
`tests/SatsaviDB.Tests/Durability/SchemaPersistenceTests.cs`.

## How to change it

- New PRAGMA: add a `case` in `PragmaCompiler.CompilePragma` (name is
  ASCII lower-cased, `SqlIdentifier.ToLowerAscii`), set column count/names with `SetNumCols`/`SetColName`, add
  a test in `PragmaTests.cs` and, if SQLite defines the output, a
  differential check. If the PRAGMA must take effect without running a
  program, see `SatsaviCommand.TryExecutePragmaDirectNonQuery` (API, handles `cache_size`) for the
  pattern.
- New DDL that changes persistent schema: write the catalog row with
  `CatalogWriter`, call `CatalogWriter.EmitSchemaCookieIncrement`, build the
  object with `SchemaObjectFactory` so `SatsaviConnection.LoadSchema`
  rebuilds it identically, mutate the schema last, and add a close/reopen
  and second-connection test to `Durability/SchemaPersistenceTests.cs`.
- New DML clause: extend the parser, the relevant `DmlCompiler` part,
  `StatementSerializer.InsertToSql`/`UpdateToSql`/`DeleteToSql` (trigger
  bodies use them), and add tests in `DmlTests.cs` plus
  `SqliteSemanticDifferentialTests.cs`.

## Known issues and risks

All "observed" items were reproduced with the built library.

- A DDL statement that is prepared but never executed, or whose transaction
  fails at COMMIT and is rolled back, still leaves its compile-time schema
  change in memory until the next schema reload.
- Unverified after the serializer rewrite (`95ff132`): statement kinds other than
  INSERT/UPDATE/DELETE/SELECT in a trigger body may still throw `NotSupportedException` from
  `StatementSerializer.ToSql` when the triggering statement compiles.
- RENAME COLUMN rewrites unqualified names in every view or trigger that
  references the table, even when the name belongs to another table in the
  same statement (SQLite resolves names first). DROP COLUMN fails if such a
  view or trigger mentions the name at all.
- `ALTER COLUMN ... SET/DROP NOT NULL`, `ADD [CONSTRAINT n] CHECK` and
  `DROP CONSTRAINT` are extensions (SQLite has no such syntax). They rewrite
  the stored definition but do not validate existing rows, so SET NOT NULL
  or ADD CHECK can leave rows that violate the stored definition.
- ALTER TABLE and CREATE INDEX on virtual tables, and RENAME of an attached
  table, are rejected or unsupported.
- `REINDEX` (`MetadataCompiler.EmitIndexRebuild`) empties each persistent
  index b-tree with `Opcode.Clear` and re-inserts every row with the
  register-form `IdxInsert` that CREATE INDEX uses (column defaults,
  expression columns and partial predicates included). In-memory
  autoindexes (no root page) are skipped; `REINDEX collation-name` is a
  no-op. `Clear` counts the removed entries as changes only when its P3 is
  not 0 (SQLite's rule), and REINDEX emits P3 = 0.
- Generated columns (`DmlCompiler.GeneratedColumns.cs`): every row image a DML statement builds (INSERT
  rows, REPLACE victims, UPSERT targets, UPDATE OLD/NEW and victims, DELETE and its RETURNING) computes STORED
  and VIRTUAL values into the row registers in dependency order (`GeneratedColumnOrder`), with column
  affinity, so NOT NULL, CHECK, UNIQUE and index keys see them like SQLite. The record keeps NULL for VIRTUAL
  columns (`EmitStoredRecord`; the file format is unchanged). UPDATE maintains indexes on generated columns
  whose inputs change (`AddDependentGeneratedColumns`). `PRAGMA table_info` hides generated columns and
  numbers the rest without them; `table_xinfo` lists all with `hidden` 2 (VIRTUAL) or 3 (STORED); `pk` is the
  position in the PRIMARY KEY; the standard type names (ANY, BLOB, INT, INTEGER, REAL, TEXT) are shown in upper
  case. A declared type keeps its arguments as written (`varchar(10)`), as in SQLite.
- `DROP TABLE` never frees the table b-tree (only its index b-trees are
  destroyed).
- Foreign keys (`DmlCompiler.ForeignKeys.cs`, ADR-0014): off by default; `ForeignKeyEmitter` emits child
  checks after INSERT/UPDATE writes, RESTRICT checks before parent writes, CASCADE / SET NULL / SET DEFAULT
  as nested statements through `VCallStmt` after the write, and NO ACTION checks after the actions. FK cursors
  start at 150 (`ForeignKeyCursorBase`). Deferred violations are re-checked at COMMIT
  (`SatsaviConnection.ResolveDeferredForeignKeyViolations`, `ForeignKeyViolationQuery`). Known gaps are listed
  in the ADR.
- Boolean PRAGMA flags parse values like SQLite (`PragmaBooleanValue`: integers, `on`/`yes`/`true`/`full`/`extra`;
  anything else is off).
- PRAGMA gaps: `temp_store`, `incremental_vacuum`, `data_store_directory` and the
  `analysis_limit`... `wal_hook` group are no-ops.
- `ANALYZE` (`MetadataCompiler.AnalyzedDatabases`) emits one `Analyze` per database: none given covers
  main and every attached database but not temp; a database name, or the database of the index or table
  found in search order (`schema.x` looks only there), selects one. Errors: "no such table: [schema.]x",
  "unknown database X". A table or index target refreshes the statistics of its whole database (SQLite
  only that table's rows; `satsavi_stat1` content differs anyway, C1). `ATTACH` with a non-literal file name
  attaches `""` (`SqlStatementCompiler.CompileAttach`). `VACUUM`
  (`MetadataCompiler.CompileVacuum`) repacks one database and does nothing for `temp` (ADR-0032).
