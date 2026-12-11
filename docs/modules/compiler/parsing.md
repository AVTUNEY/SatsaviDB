# Parsing: tokenizer, parser, AST, serializer

**Purpose.** Hand-written lexer and recursive-descent / precedence-climbing
parser that produce a mutable AST of `Statement` and `Expr` objects. The same
folder holds `StatementSerializer`, which turns AST back into SQL text for
views, subqueries, compound branches, trigger bodies and expression keys.

**Folder / namespace.** `src/SatsaviDB/Compiler/Parsing/` (`Tokenizer.cs`,
`Token.cs`, `Parser.cs`, `Parser.Select.cs`, `Parser.Expressions.cs`,
`Parser.Dml.cs`, `Parser.Ddl.cs`, `Parser.Meta.cs`) and
`src/SatsaviDB/Compiler/Ast/`. Namespace `SatsaviDB.Compiler`.
SQL normalization for the plan cache (`QueryPlanCache.Normalize`) lives in
`Infrastructure/Caching/QueryPlanCache.cs`, not here.

**Depends on / used by.** Uses `StringInterningPool` and
`SatsaviResourceLimits`. Used by `SqlCompilationPipeline`, `SatsaviCommand`,
`SatsaviConnection` (schema load parses stored `CREATE` SQL), and Planning
(`QueryOptimizer`, `PhysicalSelectCompiler.SourceSetup` re-parse view SQL).

## Invariants

- Resource limits are checked while parsing: SQL length (`Parser` ctor,
  `MaxSqlLength`), nesting (`EnterParseDepth` against both `MaxParserDepth`
  and `MaxExprDepth`), column count (`CheckColumnCount`), function args
  (`CheckFunctionArgCount`), compound terms (`ParseCompoundSelect`,
  `MaxCompoundSelect`) and variable numbers (`ParsePrimary`,
  `MaxVariableNumber`). Violations throw `SatsaviParseException` with
  `ResultCode.TooBig`.
- Parsers built without limits (view re-parse in Planning) use
  `Parser.s_defaultLimits`, not the connection's limits.
- Function names are upper-cased (`ParsePrimary`: `name.ToUpperInvariant()`);
  `SqlCompilerUtilities.AggNames` is case-insensitive.
- `?` gets the next number; `?NNN` sets the counter to at least NNN; named
  variables (`:a`, `@a`, `$a`, `#a`) get a fresh number per occurrence and
  keep `VarName` (binding by name fills all occurrences; observed
  `SELECT :a + :a` = 14 for `:a = 7`).
- `TRUE`/`FALSE` parse to integer literals 1/0; `CURRENT_DATE` etc. parse to
  zero-arg `Function` exprs; bare `rowid` parses to `ExprKind.Rowid`.
- `IS [NOT] DISTINCT FROM` parses to binary `IS NOT` / `IS`.
- A `CREATE VIEW` is parsed into `CreateTableStmt` with `IsView = true`.
- `ParseAll` sets each statement's `OriginalSql` to its own source slice
  (trailing whitespace trimmed) when the caller has not set it, so DDL run
  from a multi-statement script stores its real text in the catalog.
- `CONSTRAINT name CHECK (...)` keeps the name in `CheckExpr.Alias`
  (column and table constraints), which `ALTER TABLE ... DROP CONSTRAINT`
  matches and CHECK failures report as `table.name`.
- `CREATE TEMP TRIGGER` sets `CreateTriggerStmt.Temp`; `CREATE VIEW temp.v`
  sets `Temp` (other view qualifiers are still dropped). `CREATE TEMP INDEX`
  and `CREATE TEMP VIRTUAL TABLE` are syntax errors, as in SQLite.

## Key types

| Type | File | Role |
|---|---|---|
| `Tokenizer` | `Parsing/Tokenizer.cs` | Lexer with two-token lookahead (`Peek`, `LookAhead(1)`); interns identifiers when given a pool |
| `SatsaviParseException` | `Parsing/Tokenizer.cs` | Parse error with `Position` and `ResultCode` |
| `Token`, `TokenType` | `Parsing/Token.cs` | Token struct and enum |
| `Parser` | `Parsing/Parser*.cs` | `ParseOne`, `ParseAll`, `ParseSelect`, `ParseExpr` |
| `Statement` and subclasses | `Ast/*.cs` | AST; `Statement.OriginalSql` set by the pipeline |
| `Expr`, `ExprKind` | `Ast/ExpressionAst.cs` | One class for all expression kinds; `Collation` is a field, not a node |
| `Select`, `FromItem`, `ResultColumn`, `WindowSpec`, `CteDefinition` | `Ast/SelectAst.cs` | Compound selects are a linked list via `Select.Prior` (rightmost node is the root) |
| `StatementSerializer` | `Ast/StatementSerializer.cs` | AST to SQL (`ToSql`, `SelectToSql`, `SelectBranchToSql`, `ExprToSql`, `CteToSql`) |

## Flow

`Parser.ParseStatement` dispatches on the first token. Expressions use
`ParseBinaryExpr(minPrec)` with the table in `GetBinaryOp` (OR 1, AND 2,
NOT 3, IN/LIKE/GLOB/REGEXP/MATCH/BETWEEN/IS/ISNULL/NOTNULL 4, comparisons 5,
`& | ^` 6, `<< >>` 7, `+ -` 8, `* / %` 9, `||` 10, `-> ->>` 11), then
`ParseUnary`, `ParsePostfix` (ISNULL, NOTNULL, COLLATE), `ParsePrimary`.

String interning: `Tokenizer.ReadIdentifierOrKeyword` calls
`StringInterningPool.Intern` on identifiers and keywords only (not literals).
The pool instance is per connection (`SatsaviConnection._stringPool`);
`SatsaviCommand` parse paths pass none.

`StatementSerializer` users: view definitions (`DdlCompiler`,
`SatsaviConnection.ParseCreateTable` -> `TableInfo.ViewSql`), runtime
subqueries (`ExprCompiler` IN/scalar/EXISTS), compound branches
(`CompoundSelectCompiler`), trigger bodies (`TriggerCompiler.EmitTriggers`),
and string keys for expression identity (`Binder.ContainsSameSource`,
`CompileContext.GetExprSqlKey`, Planning aggregate code).

## Process-wide state

- `Tokenizer.Keywords`: static case-insensitive dictionary, read-only.
- `Parser.s_defaultLimits`: static default limits, private, never mutated.
- No other statics. Interning state belongs to the caller's pool.

## Tests

`tests/SatsaviDB.Tests/Compiler/TokenizerStringInterningIntegrationTests.cs`,
`ParserRecordCodecTests.cs`, `CompilerPipelineBoundaryTests.cs`
(parse-error translation), `CompilerConsistencyTests.cs`;
`tests/SatsaviDB.Tests/Sql/ResourceLimitTests.cs` (limits),
`FeatureProbeTests.cs`, `CoreGapProbeTests.cs`.

## How to change it

- New keyword: add to `Tokenizer.Keywords` and `TokenType`; if it can still
  be a column/table name, add it to `Parser.IsKeywordUsedAsId`. Several
  parser paths compare `TokenType.Id` text instead of keyword token types;
  check both (see known issues).
- New syntax inside expressions: extend `GetBinaryOp`/`ParsePrimary`, then
  `ExprCompiler.Compile`, `Binder.BindExpression` (or let it throw so the
  fallback path is used), and `StatementSerializer.ExprToSql`, or the syntax
  will be lost inside views and subqueries.
- Add a differential test in `SqliteSemanticDifferentialTests.cs` for any
  SQLite-defined behavior.

## Known issues and risks

Items marked "observed" were reproduced against the built library.

- No end-of-input check: `Parser.ParseOne` returns after one statement and
  ignores the rest (observed: `SELECT 1 garbage garbage2` returns 1).
- `StatementSerializer` is lossy, which corrupts views and runtime
  subqueries: `ExprToSql` emits `CAST(x AS )` (uses `e.Name`, not
  `CastType`); drops `Negated` for LIKE/GLOB/BETWEEN/IN/EXISTS, `Distinct`
  on aggregate calls, `Collation`, `Filter`, ESCAPE; REGEXP falls to the
  `_` default (`?`). `SelectToSql` drops `Ctes`, `WindowDefs`, VALUES and
  table-function FROM items, NATURAL/RIGHT/FULL/CROSS join kinds, NULLS
  ordering, and writes `WITH TIES` before `OFFSET`. `InsertToSql` drops
  `SelectSource`, DEFAULT VALUES, upsert and RETURNING; `UpdateToSql` drops
  FROM/ORDER BY/LIMIT. Observed: a view with `CAST` fails on read with
  "Expected identifier, got RParen"; a view `WHERE b NOT LIKE 'x'` returns
  the LIKE rows; a view with a CTE fails "no such table".
- Integer literals beyond `long` become 0 (`ParsePrimary`:
  `long.TryParse ... : 0`); SQLite makes them REAL (observed
  `SELECT 9223372036854775808` = 0). Hex literals over 16 digits throw a raw
  `OverflowException` from `Convert.ToInt64`.
- `BETWEEN` bounds are parsed with `ParseBinaryExpr(9)`, so additive bounds
  fail (observed: `5 BETWEEN 1+1 AND 9` -> "Expected And but got Plus").
- `x NOT NULL` (two words): `ParseBinaryExpr` consumes NOT, then breaks
  without restoring it; the result is `x` (observed `SELECT 1 NOT NULL`
  returns 1).
- `END [TRANSACTION]` is not dispatched (`ParseStatement` has no `End` case
  although `ParseCommit` accepts it); observed parse error.
- `VACUUM INTO 'f'` is silently ignored: `ParseVacuum` looks for an `Id`
  token "INTO" but the tokenizer returns `TokenType.Into`; the rest is
  dropped by the missing EOF check, and `SqlStatementCompiler` ignores
  `VacuumStmt.IntoFile` anyway (observed: no file created).
- Foreign-key actions do not parse: `ParseInlineConstraint` and
  `ParseTableConstraint` test for `TokenType.Id` "DELETE"/"UPDATE", but those
  words are keyword tokens. `REFERENCES p(id) ON DELETE CASCADE` fails with
  "Expected RParen but got Delete" (observed). `ParseFkActionKind` has the
  same problem for SET NULL / SET DEFAULT (`TokenType.Set`).
- `TryConflictClause` consumes `ON` even when no `CONFLICT` follows.
- Unsupported grammar (parse error, observed or by code): row values
  `(a,b) = (1,2)`; `WITH`/`VALUES` as a parenthesized expression subquery
  (`ParsePrimary` and `ParseIn` only accept `SELECT`); multi-word CAST types
  (`DOUBLE PRECISION`); `CREATE VIEW v(cols)`; column constraints after
  `GENERATED ... AS (...)`; the `AS (expr)` generated-column short form;
  parenthesized joins; `INDEXED BY`/`NOT INDEXED`; multiple upsert clauses;
  aliases on `DELETE`.
- Top-level `VALUES (1),(2)` returns only the first row
  (`ParseSimpleSelect` reads one row; observed).
- `WITH ... SELECT ... UNION ...` through `ParseSelect` parses only a simple
  select after the CTEs; via `ParseWithPrefixed` the CTEs attach only to the
  rightmost branch and the compound compiler loses them (observed
  "no such table: x").
- Window `EXCLUDE ...` is skipped token by token and ignored
  (`ParseWindowSpecBody`).
- Silently dropped: `INSERT INTO t AS alias` alias; schema qualifier in
  `CREATE VIEW`; `CREATE UNIQUE TABLE` accepts and ignores UNIQUE.
- Lexer leniency: unterminated string literals and quoted identifiers are
  accepted to end of input (observed `SELECT 'abc` returns `abc`);
  `x'zz'` is accepted (decoded later as zero bytes); `^` is an operator
  that evaluates to NULL (observed). The BOM check compares three `char`s
  `\xEF\xBB\xBF`, which never matches a decoded `U+FEFF`; Unverified: a
  leading U+FEFF is then lexed as an identifier start (`IsIdStart` accepts
  any char > 0x7F).
- Operator precedence differs from SQLite: `=` and `<` share level 5
  (SQLite binds `<,<=,>,>=` tighter), `&`/`|` and `<<`/`>>` are on different
  levels, and `IS`/`IN`/`LIKE` sit below comparisons.
