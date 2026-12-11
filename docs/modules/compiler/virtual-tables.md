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

- One `FtsIndex` per FTS `TableInfo`, i.e. per connection's schema.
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
- Query grammar (`ParseOr` -> `ParseAnd` -> `ParseNot` -> `ParseAtom`):
  quoted phrases, `( )`, `OR`, `AND` (also implicit), and prefix `NOT` /
  `-`. `ParseNot` builds `Not(Left = Term "", Right = atom)`.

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
rebuilt from token text) -> `MetadataCompiler` emits
`CreateVirtualTable` with P4 `name|||module|||arg1|||...` -> the executor
creates the `TableInfo` and `FtsIndex`. INSERT/DELETE on the table open it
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
`tests/SatsaviDB.Tests/Sql/VirtualTableTests.cs` (SQL surface).

## How to change it

- Tokenizer or stemmer change: update `Tokenize`/`PorterStem` and make sure
  `EvalPhrase` and `MatchingTokens` normalize the same way; add cases to
  `FtsIndexTests.cs`.
- New query operator: extend `TokenizeQuery`, `ParseQuery`, `QueryNode`,
  `EvalQuery`, `CollectTerms`; test through `VirtualTableTests.cs`.
- Anything persistent needs executor and catalog work first (see below).

## Known issues and risks

- Not persistent: FTS virtual tables and their contents exist only in the
  creating connection's memory. Observed: after close and reopen,
  `SELECT ... FROM docs` fails with "no such table: docs". Other
  connections to the same file never see them (Unverified, inferred from
  the per-connection `DatabaseSchema`).
- `NOT` / `-` never match anything: `ParseNot` makes the left side an
  empty term, `EvalQuery` evaluates `Term ""` to an empty set, and the
  `Not` case intersects with it. Any query containing NOT returns no rows.
  Observed: `MATCH 'other NOT world'` and `MATCH 'other -world'` return
  nothing while `MATCH 'other'` returns the row.
- `CollectTerms` visits the right child of a `Not` node twice (it recurses
  into `Left` and `Right`, then `Right` again for `Not`), so negated terms
  are added to the highlight/BM25 term list, twice.
- `CREATE VIRTUAL TABLE` arguments are re-joined token values separated by
  spaces, so quoting and punctuation inside module arguments are lost
  (`ParseCreateVirtualTable`).
- `MATCH` against anything that is not a column naming an FTS table in
  scope is compiled to constant 1 (see expressions.md).
- `EvalPhrase` lower-cases phrase terms that `Tokenize` has already
  stemmed and lower-cased; harmless but redundant.
