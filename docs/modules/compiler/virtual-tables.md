# Virtual tables (FTS5, R-tree)

**Purpose.** `FtsIndex` is an in-memory full-text index that emulates the
SQLite FTS5 surface used by SatsaviDB: an inverted index with Porter
stemming, boolean/phrase/prefix queries, BM25 scoring, match positions for
highlighting, and the vocabulary rows behind `fts5vocab`. The compiler side
of virtual tables is small: parsing `CREATE VIRTUAL TABLE` and emitting
`Opcode.CreateVirtualTable`; the executor builds and maintains the index.

**Folder / namespace.** `src/SatsaviDB/Compiler/VirtualTables/FtsIndex.cs`,
namespace `SatsaviDB.Compiler`. Related: `Parser.ParseCreateVirtualTable`
(`Parsing/Parser.Ddl.cs`), `MetadataCompiler.Compile(CreateVirtualTableStmt)`,
`TableInfo.IsFts5/FtsIndex/IsRTree/RTreeIndex/IsFts5Vocab`
(`Schema/SchemaTypes.cs`), the `MATCH` case in
`ExprCompiler.CompileBinary`.

**Depends on / used by.** No dependencies beyond the BCL. Created by
`VdbeExecutor.VirtualTableOps` (`table.FtsIndex = new FtsIndex { ... }`),
attached to cursors in `VdbeExecutor.CursorOpenOps` (`cur.FtsTable`,
`GetSortedVocab` for vocab tables), queried by
`Functions/BuiltinFunctions.Pattern.cs` (`fts_match`, highlight/snippet
helpers via `Match`, `ParseQueryTerms`, `Docs`).

## Invariants

- One `FtsIndex` or `RTreeIndex` per virtual `TableInfo`, i.e. per connection's
  schema. It is a cache: the durable copy of every row is the content table
  `TableInfo.ContentTable` (`id INTEGER PRIMARY KEY, c0..cN`), named
  `<name>_content` for fts5 (ADR-0005) and `<name>_rowid` for rtree and
  rtree_i32 (ADR-0030). `VdbeExecutor.WriteVirtualTableContent` writes the
  inserted record (or deletes the row) in that b-tree inside the same statement
  before the in-memory index changes. A missing content table fails with
  `Corrupt` on read and write (`SatsaviConnection.VirtualTableContent`).
- A virtual table and its content table live in the same database (main, temp
  or attached). `FtsIndex.ContentTable` and `RTreeIndex.ContentTable` hold the
  content table's key (`DatabaseSchema.QualifiedKey`: `name` in main,
  `schema.name` elsewhere; `SchemaObjectFactory.UseQualifiedContentTable`);
  `VirtualTableContent` resolves it to that database's B-tree and root page.
  Cursor opens, `FtsScan` and the first argument of `fts_match` and the
  auxiliary functions carry the table key (`SchemaRouting.TableTag`), which
  `FindTableByKey`/`FindFtsTable` resolve; fts5vocab reads the FTS table of
  its own database.
- `TableInfo.ContentCacheStale` marks the cache out of date. It is set when a
  content write fails, on schema load, `RebaseLogicalStorageState` (another connection committed), every
  rollback (`RollbackIndexChanges`, savepoint rollback, `Halt` with an error)
  and `MarkVirtualTablesStale`. `SatsaviConnection.EnsureVirtualTableCurrent`
  builds a fresh index object from the content b-tree (records decoded with
  `VdbeExecutor.DecodeRecordStrings` or `DecodeRecordDoubles`, exactly as on
  insert); it runs when an FTS, fts5vocab or R-tree cursor opens and in the FTS
  SQL functions (`FindFtsTable`). A statement that already holds the old object
  keeps reading it. Queries with no rollback or commit in between reuse the
  object; in WAL mode the connection's own commit also marks it stale.
- `RTreeIndex` (`Schema/SchemaTypes.cs`): `StoreRecord` and `Remove` are the only
  mutators of `Entries`. Scans must return ascending ids, because the planner
  treats the id column as the rowid and skips the sorter: `EnumerateRowids` and
  `ExecuteRTreeFilter` sort when the dictionary order is not ascending.
  `TryGetUnusedRowid` gives largest stored id + 1 (a random free id after
  `long.MaxValue`), as SQLite, and does not depend on deleted rows.
- The R-tree id column is a rowid alias without a rowid b-tree:
  `AccessPathPlanner.Plan` gives id equality only, never `RowidRange`.
- Column layout: `TableInfo.Columns` is `[<table name>, user columns...]`
  (`SchemaObjectFactory.CreateFtsTable`). Column 0 is the hidden MATCH
  column: `ExecuteColumn` returns the rowid for it, and column n reads
  `Docs[rowid][n]`, the decoded record including the leading NULL. The
  content b-tree stores that same record, so its first value is the NULL
  in the `id` slot. The binder hides column 0 from `*` and from INSERT
  without a column list (binding.md).
- `Index(rowid, values, record)` first calls `Remove(rowid)`, so re-indexing a row
  replaces its terms. `values` is the text of each column (null for NULL) and
  `record` the stored row, which column reads decode, so numbers and NULL keep
  their type.
- `_postings` maps term -> rowid -> positions (`column << 32 | token`, ascending).
  UNINDEXED columns (`UnindexedColumns`) have no terms.
- `FtsTokenizer` ports `unicode61` (default; `remove_diacritics`, `tokenchars`,
  `separators`), `ascii`, `porter` (wraps either) and `trigram`
  (`case_sensitive`). Nothing is stemmed unless the table says
  `tokenize = 'porter'`. `PorterStemmer` follows FTS5's rules; it was compared
  with FTS5 on 234,454 words. `categories` is accepted and ignored.
- `FtsOptions.Parse` reads the module arguments. `CREATE VIRTUAL TABLE` uses
  `strict: true` and reports FTS5's errors; loading a schema uses
  `strict: false`, so a file made by an older version always opens.
- `FtsQueryParser` follows `fts5parse.y`: `OR` < `AND` < `NOT`, implicit AND
  between phrases, `+`, `*`, `^`, `NEAR(...)`, column filters. Operators are
  upper case. A phrase without tokens is dropped beside other phrases and
  matches nothing alone (`FtsNodeKind.Nothing`).
- `FtsIndex.Rows` evaluates the tree as rowid sets; `Matches` evaluates it for
  one row and collects phrase positions. `Match` returns ascending rowids (`FtsMatches`), which the connection caches. `KeepNearPositions` ports
  `fts5ExprNearIsMatch`. Rows are scanned in rowid order.
- `Rank` is FTS5's bm25: per phrase `ln((N - n + 0.5) / (n + 0.5))`, at least
  1e-6, with column weights. The weights of the last query are cached until the
  index changes (`ForgetDerivedState`).

## Key types

| Type / member | Role |
|---|---|
| `FtsIndex.Docs` | rowid -> text of each column |
| `Index`, `Remove` | Maintain the index for one row |
| `Match(query)`, `FindPhraseInstances`, `Rank` | Rowid set, positions and score for a query |
| `FtsTokenizer`, `PorterStemmer`, `FtsOptions`, `FtsQueryParser` | Splitting, stemming, table options, query syntax |
| `FtsAuxiliaryFunctions` | Binds `rank`, `bm25`, `highlight`, `snippet` to the MATCH of their table |
| `GetSortedVocab` | `(term, doc, cnt)` rows for `fts5vocab` |
| `RTreeIndex` (`Schema/SchemaTypes.cs`) | Cache of an R-tree table: id -> coordinates, linear range filter |

`TableFunctions` lists the table functions. `pragma_X(arg, schema)` runs `PRAGMA schema.X(arg)` as a nested statement
(`ReadPragmaRows`); `pragma_table_info` reads `PragmaCompiler.TableInfoRows` directly. The name may be written without
parentheses when no table or CTE has it. An unknown name fails with `no such table`.

## Flow

`CREATE VIRTUAL TABLE docs USING fts5(title, body)` ->
`Parser.ParseCreateVirtualTable` (module name lower-cased, each argument
rebuilt from token text) -> `MetadataCompiler.Compile(CreateVirtualTableStmt)`
picks the database (`DdlCompiler.CreationSchema`: `temp.` and attached names
as for tables),
builds the `TableInfo` with `SchemaObjectFactory.CreateVirtualTable` and emits
the catalog rows: `('table', docs, docs, 0, 'CREATE VIRTUAL TABLE ...')` and,
for fts5 and rtree, a `CreateBtree` plus the content table's row. fts5vocab gets
only its own row. The first such row raises the schema format to 5 (ADR-0016).
On open `SatsaviConnection.LoadTableRow` recognises `CREATE VIRTUAL`
SQL and rebuilds the same `TableInfo`. `DROP TABLE docs` deletes both rows.
INSERT/DELETE on the table open it
with `OpenWrite` by name (`DmlCompiler`), and the executor calls
`Index`/`Remove`. `WHERE docs MATCH 'q'` compiles to
`fts_match(table, rowid, q)` when the left operand names an FTS table in
scope (`ExprCompiler.TryCompileFtsMatch`; the planners extract the same term
for `FtsScan`). `FtsMatchTarget` decides what the left operand means: the table
name or alias (also `d.d`) searches every column; a user column (`title`,
`d.title`) searches that column by rewriting the query to
`'{title} : (' || q || ')'`; `d = 'q'` on the table name is a MATCH as in FTS5.
`FROM d('q')` and `FROM aux.d('q')` are rewritten by
`FtsMatchTarget.RewriteTableFunctionCalls` (called from
`NameResolver.ResolveSimpleSelect`; unqualified names use the search order) to
`FROM d` plus `d MATCH 'q'` in WHERE (in ON for a LEFT JOIN). Built-in table
functions accept and ignore a schema prefix, as SQLite's eponymous tables.
`FtsAuxiliaryFunctions.Bind` (called from `NameResolver.ResolveSimpleSelect`)
rewrites `highlight`, `snippet`, `bm25` and the `rank` column of an FTS table to
`FTS_HIGHLIGHT(d, query, ...)` and so on, where `query` is the MATCH of that table
in the same SELECT (several are joined with AND) or NULL.
`TryCompileFtsAuxiliaryFunction` adds the row's rowid. Without a MATCH `rank` is
NULL, `bm25` is 0 and `highlight` returns the plain text. The functions are in
`BuiltinFunctions.FtsAuxiliary.cs` and port `fts5HighlightCb`/`fts5SnippetFunction`.
`INSERT INTO d(d) VALUES ('optimize' | 'rebuild' | 'integrity-check' | 'merge')`
does nothing; other commands fail with `SQL logic error`.

## Process-wide state

No statics with data (`PorterStemmer` has read-only suffix tables). Instance state is mutable and has no locking;
Unverified: safe only because a connection runs one operation at a time.

## Tests

`tests/SatsaviDB.Tests/Sql/FtsIndexTests.cs` (unit tests on `FtsIndex`),
`tests/SatsaviDB.Tests/Sql/VirtualTableTests.cs` (SQL surface), `Sql/FtsColumnFilterDifferentialTests.cs`,
`Sql/RTreeDmlDifferentialTests.cs`, `Durability/RTreePersistenceTests.cs` (reopen, rollback, second
connection), `Durability/RTreeCrashRecoveryTests.cs` (crash points and I/O faults, in the durability gate),
`Sql/AttachedVirtualTableDifferentialTests.cs` (attached and temp databases).

## How to change it

- Any full-text change: run `tools/query-comparison/compare_fts.py 1 1500` and add
  the case to `FtsSearchDifferentialTests.cs`.
- A new persistent module: set `TableInfo.ContentTable` in `SchemaObjectFactory`,
  write rows through `WriteVirtualTableContent`, add a rebuild branch to
  `EnsureVirtualTableCurrent` and the content table's suffix to
  `VirtualTableContentName` in `SatsaviDB.Console/Cli/Shell.cs` (`.dump`).

## Known issues and risks

- ALTER TABLE on any virtual table is rejected (SQLite allows RENAME).
- R-tree differences from SQLite: coordinates are doubles (SQLite stores 32-bit
  floats, rounded outwards, and integers for rtree_i32); text coordinates read as
  0; boxes with min > max are accepted (`rtree constraint failed` in SQLite), and
  the range filter can miss them; the column count is not checked; `+aux` columns
  are read back as numbers; UPSERT and triggers on the table are accepted; a
  non-integer id fails with `datatype mismatch` (SQLite casts it).
- The content table is an ordinary table: direct writes to it do not refresh the
  cache of the same connection, and an index or trigger created on it is not
  maintained by writes to the virtual table (DROP TABLE removes both).
- `CollectTerms` visits the right child of a `Not` node twice (it recurses
  into `Left` and `Right`, then `Right` again for `Not`), so negated terms
  are added to the highlight/BM25 term list, twice.
- `CREATE VIRTUAL TABLE` arguments are re-joined token values separated by
  spaces, so quoting and punctuation inside module arguments are lost
  (`ParseCreateVirtualTable`).
- `MATCH` whose left operand is not an FTS table or column in scope is
  compiled to constant 1 (see expressions.md).
- An aliased FTS table accepts `x MATCH 'q'` (SQLite fails with
  `no such column: x`). LEFT JOIN with FTS conditions in ON does not filter
  the FTS side (observed, also before the column-filter change).
- Ranking and highlighting of queries with NOT, or OR with phrases, NEAR or
  column filters, can differ: FTS5 also counts phrases of a side that did not
  match when its scan stands on the same row.
- An invalid MATCH query on an empty table returns no rows instead of an error
  when the plan scans the table (`SELECT count(*)`).
- `content=`, `detail=`, `prefix=`, `columnsize=` are accepted and ignored;
  `rank MATCH 'bm25(...)'` and fts5vocab types other than `row` are not supported.
- `EvalPhrase` lower-cases phrase terms that `Tokenize` has already
  stemmed and lower-cased; harmless but redundant.
