# Virtual tables (FTS index)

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

- One `FtsIndex` per FTS `TableInfo`, i.e. per connection's schema. It is a
  cache: the durable copy of every row is the shadow table `<name>_content`
  (`id INTEGER PRIMARY KEY, c0..cN`, see ADR-0005). `VdbeExecutor.WriteFtsContent`
  writes the inserted record (or deletes the row) in that b-tree inside the
  same statement before the in-memory index changes.
- `TableInfo.FtsIndexStale` marks the cache out of date. It is set on schema
  load, `RebaseLogicalStorageState` (another connection committed), every
  rollback (`RollbackIndexChanges`, savepoint rollback, `Halt` with an error)
  and `MarkFtsIndexesStale`. `SatsaviConnection.EnsureFtsIndexCurrent` rebuilds
  a fresh `FtsIndex` from the content b-tree (records decoded with
  `VdbeExecutor.DecodeRecordStrings`, exactly as on insert); it runs when an
  FTS or fts5vocab cursor opens and in the FTS SQL functions (`FindFtsTable`).
- `PorterStem` applies steps 1a-5b in place on a buffer of length + 2 (step
  1b may append `e`; every other step shortens or replaces) and allocates a
  new string only when the word changed.
- Column layout: `TableInfo.Columns` is `[<table name>, user columns...]`
  (`SchemaObjectFactory.CreateFtsTable`). Column 0 is the hidden MATCH
  column: `ExecuteColumn` returns the rowid for it, and column n reads
  `Docs[rowid][n]`, the decoded record including the leading NULL. The
  content b-tree stores that same record, so its first value is the NULL
  in the `id` slot. The binder hides column 0 from `*` and from INSERT
  without a column list (binding.md).
- `Index(rowid, values)` first calls `Remove(rowid)`, so re-indexing a row
  replaces its terms; `Remove` uses the stored per-document tokens
  (`_docTokens`) when present.
- Tokens: maximal runs of letters, digits or `_`, lower-cased with
  `char.ToLowerInvariant`, then `PorterStem` (`Tokenize`). Query terms are
  stemmed the same way (`MatchingTokens`); a trailing `*` is a prefix match
  on the stemmed prefix.
- Every mutation calls `InvalidateCaches` (vocab list and matching-token
  cache). The caches are also versioned by `Inverted.Count`.
- `AvgDocLength`, `DocLengths` and per-document term frequencies are kept
  current for `Bm25Score`.
- Query grammar follows FTS5 precedence (`ParseOr` -> `ParseAnd` ->
  `ParseNot` -> `ParseAtom`): `OR` lowest, `AND` (also implicit), then binary
  `NOT` (`a NOT b` = rows matching a and not b, left-associative); quoted
  phrases and `( )`. A leading `NOT` fails with FTS5's
  `fts5: syntax error near "NOT"`. `-term` excludes term from the rows
  matched so far (FTS3/4 syntax; FTS5 reads `-` as a column filter, so this
  is a known difference). `Not` nodes with no left side mean "all rows".
  Negated terms are not collected for highlighting or BM25 (`CollectTerms`).
- Column filters follow FTS5: `col : atom`, `{c1 c2} : atom` and `- col : atom` /
  `-{...} : atom` (every column except those) restrict the next term, phrase or
  parenthesised group (`TryParseColumnFilter`, `RestrictToColumns` pushes the set
  down to every term and phrase). `TokenizeQuery` splits `:`, `{` and `}` into
  their own tokens. Filter sets hold `Docs` indexes (content column + 1, slot 0 is
  the hidden column); a term is checked against `_docTokens` of those columns
  (`DocumentHasTokenInColumns`). An unknown column fails with
  `no such column: X`. A `-` followed by a column filter is a column negation,
  otherwise the FTS3 exclusion above.
- `PorterStem` works on a char buffer with two spare slots (step 1b may
  append `e`; every other step shortens or rewrites in place), applies steps
  1a, 1b, 1c, 2-4 (`ApplyStepRulesSpan`, `ApplyStep4Span`), 5a and 5b, and
  returns the input string unchanged when nothing was stripped.
  `SpanEndsWith` is an ordinal, case-sensitive suffix test.

## Key types

| Type / member | Role |
|---|---|
| `FtsIndex.Inverted` | term -> `SortedSet<long>` of rowids |
| `FtsIndex.Docs` | rowid -> original column values |
| `Index`, `Remove` | Maintain the index for one row |
| `Match(query)` | Rowid set for a query |
| `Bm25Score`, `FindMatchPositions`, `ParseQueryTerms` | Ranking and highlight support |
| `GetSortedVocab` | `(term, doc, cnt)` rows for `fts5vocab` |
| `Tokenize`, `PorterStem` | Static tokenizer and stemmer |
| `RTreeIndex` (`Schema/SchemaTypes.cs`) | Companion in-memory R-tree emulation (linear `QueryRange`) |

## Flow

`CREATE VIRTUAL TABLE docs USING fts5(title, body)` ->
`Parser.ParseCreateVirtualTable` (module name lower-cased, each argument
rebuilt from token text) -> `MetadataCompiler.Compile(CreateVirtualTableStmt)`
builds the `TableInfo` with `SchemaObjectFactory.CreateVirtualTable` and emits
the catalog rows: `('table', docs, docs, 0, 'CREATE VIRTUAL TABLE ...')` and,
for fts5, a `CreateBtree` plus `('table', docs_content, ...)`. fts5vocab gets
only its own row. R-tree tables are still created in memory only (no catalog
row). On open `SatsaviConnection.LoadTableRow` recognises `CREATE VIRTUAL`
SQL and rebuilds the same `TableInfo`. `DROP TABLE docs` deletes both rows.
INSERT/DELETE on the table open it
with `OpenWrite` by name (`DmlCompiler`), and the executor calls
`Index`/`Remove`. `WHERE docs MATCH 'q'` compiles to
`fts_match(table, rowid, q)` when the left operand names an FTS table in
scope (`ExprCompiler.CompileBinary` case `"MATCH"`).

## Process-wide state

No statics with data (`_step2Rules`, `_step3Rules`, `_step4Suffixes` are
read-only stemmer tables). Instance state is mutable and has no locking;
Unverified: safe only because a connection runs one operation at a time.

## Tests

`tests/SatsaviDB.Tests/Sql/FtsIndexTests.cs` (unit tests on `FtsIndex`),
`tests/SatsaviDB.Tests/Sql/VirtualTableTests.cs` (SQL surface), `Sql/FtsColumnFilterDifferentialTests.cs`.

## How to change it

- Tokenizer or stemmer change: update `Tokenize`/`PorterStem` and make sure
  `EvalPhrase` and `MatchingTokens` normalize the same way; add cases to
  `FtsIndexTests.cs`.
- New query operator: extend `TokenizeQuery`, `ParseQuery`, `QueryNode`,
  `EvalQuery`, `CollectTerms`; test through `VirtualTableTests.cs`.
- A new persistent module needs a catalog row (ADR-0005), a durable store
  for its rows, and a rebuild path in `SatsaviConnection.SchemaLoad.cs`.

## Known issues and risks

- R-tree tables (`rtree`, `rtree_i32`) and their rows are memory-only and
  disappear on reopen. ALTER TABLE on any virtual table is rejected.
- `CollectTerms` visits the right child of a `Not` node twice (it recurses
  into `Left` and `Right`, then `Right` again for `Not`), so negated terms
  are added to the highlight/BM25 term list, twice.
- `CREATE VIRTUAL TABLE` arguments are re-joined token values separated by
  spaces, so quoting and punctuation inside module arguments are lost
  (`ParseCreateVirtualTable`).
- `MATCH` against anything that is not a column naming an FTS table in
  scope is compiled to constant 1 (see expressions.md), so `title MATCH 'x'`
  matches every row and `d.title MATCH 'x'` searches every column (SQLite
  restricts both to `title`). The `d('query')` and `d = 'query'` forms return
  no rows. `highlight`/`snippet` return NULL: their first argument evaluates
  the hidden column (the rowid), not the table name.
- `EvalPhrase` lower-cases phrase terms that `Tokenize` has already
  stemmed and lower-cased; harmless but redundant.
