# Parsing: tokenizer, parser, AST, serializer

**Purpose.** Hand-written lexer and recursive-descent / precedence-climbing
parser that produce a mutable AST of `Statement` and `Expr` objects. The same
folder holds `StatementSerializer`, which turns AST back into SQL text for
views, subqueries, compound branches, trigger bodies and expression keys.

**Folder / namespace.** `src/SatsaviDB/Compiler/Parsing/` (`Tokenizer.cs`,
`Token.cs`, `Parser.cs`, `Parser.Select.cs`, `Parser.Expressions.cs`,
`Parser.RowValues.cs`, `Parser.Dml.cs`, `Parser.Ddl.cs`, `Parser.Meta.cs`) and
`src/SatsaviDB/Compiler/Ast/`. Namespace `SatsaviDB.Compiler`.
The plan cache (`Infrastructure/Caching/QueryPlanCache.cs`) keys on the SQL as
written; nothing rewrites the text before parsing.

**Depends on / used by.** Uses `StringInterningPool` and
`SatsaviResourceLimits`. Used by `SqlCompilationPipeline`, `SatsaviCommand`,
`SatsaviConnection` (schema load parses stored `CREATE` SQL), and Planning
(`QueryOptimizer`, `PhysicalSelectCompiler.SourceSetup` re-parse view SQL).

## Invariants

- `ParseOne` parses exactly one statement: leading/trailing `;` are allowed,
  any other trailing token fails with SQLite's `near "X": syntax error`, and
  a second statement after `;` fails ("only one statement can be prepared at
  a time"; scripts go through `ParseAll`).
- Integer literals that do not fit in `long` become REAL; `-9223372036854775808`
  is the integer `long.MinValue` (`ParseUnary`); hex literals take at most 16
  significant digits ("hex literal too big: 0x...") and wrap to negative
  like SQLite (`ParseIntegerLiteral`).
- Unary `+` on a literal returns the literal; on anything else it stays an
  `ExprKind.Unary` node named `+` (serialized `+x`), because `+x` has no
  affinity and is not a plain column (SQLite's way to turn off affinity and
  index use).
- Precedence is SQLite's (see Flow). BETWEEN bounds (`ParseBetween`): the low
  bound takes anything tighter than AND; the high bound takes arithmetic, bit
  and `<`/`<=`/`>`/`>=` operators but not `=`/`!=`/IS/IN/LIKE.
- The lexer never returns an invalid token: unterminated strings, quoted
  identifiers and blob literals, `12abc`, `^`, `!`, a lone `@` and other unknown
  characters throw `unrecognized token: "..."` (`Tokenizer.Unrecognized`).
  Catalog text is read by the same lexer.
- Row values exist only while parsing (`ExprKind.Row`, `Parser.RowValues.cs`).
  Comparisons, BETWEEN, `CASE row WHEN row` and `IN` over rows are rewritten to
  AND/OR of field comparisons; `row IN (SELECT ...)` and `row = (SELECT ...)`
  read the subquery through a CTE named `__row`. Duplicated operands are deep
  copies (`AstCloner`). Any other use is `row value misused` (`RequireScalar`).
- `VALUES (..), (..)` becomes `SELECT * FROM (VALUES ...)`; a single row becomes
  a SELECT with result names `column1..N` (`SelectFromValues`). As in SQLite a
  VALUES term takes no ORDER BY or LIMIT. INSERT keeps its own row list unless a
  compound operator follows.
- `x NULLS LAST` (ascending) and `x DESC NULLS FIRST` in a plain SELECT, UPDATE
  or DELETE are rewritten to an extra `x IS NULL` term (`NullsOrdering`,
  select.md). Compound and window ORDER BY keep the flag on `OrderByItem`
  (`ReversesNulls`); NULLS placements that match the default are dropped.
- `WindowSpec.IsReference` separates `OVER w` from `OVER (w ...)`, and
  `HasExplicitFrame` records a written frame; `WindowSpecResolver` (binding.md)
  needs both.
- `LIMIT a, b` means OFFSET a LIMIT b (`ParseLimitAndOffset`, SELECT, UPDATE,
  DELETE). `END [TRANSACTION]` is COMMIT.

- WITH lists have one parser (`ParseCommonTables`): column lists, `[NOT] MATERIALIZED` (no effect) and nested WITH are
  accepted everywhere. It sets `Statement.HasCtes`, which turns on CTE scoping (binding.md).
- `FROM a JOIN (b JOIN c ON ...) ON ...` is flattened while parsing (`AddFromItem`).

- Resource limits are checked while parsing: SQL length (`Parser` ctor,
  `MaxSqlLength`), nesting (`EnterParseDepth` against both `MaxParserDepth`
  and `MaxExprDepth`), column count (`CheckColumnCount`), function args
  (`CheckFunctionArgCount`), compound terms (`ParseCompoundSelect`,
  `MaxCompoundSelect`) and variable numbers (`ParsePrimary`,
  `MaxVariableNumber`). Violations throw `SatsaviParseException` with
  `ResultCode.TooBig`.
- Parsers built without limits (view re-parse in Planning) use
  `Parser.s_defaultLimits`, not the connection's limits.
- Function names are upper-cased (`ParsePrimary`: `name.ToUpperInvariant()`)
  and the spelling as written is kept in `FunctionCallExpr.Spelling` (a
  subclass, so other nodes stay the same size), which only error messages read
  (`NameResolver.CheckFunctionCall`: "no such function: Nofunc", as SQLite).
  Copies made by the planner are plain `Expr`s without it. `StatementSerializer`
  writes the upper-case name, so the round-trip test ignores `Spelling`. `SqlCompilerUtilities.AggNames` folds
  ASCII case.
- Identifiers keep the spelling of the source text (quoted ones without the
  quotes); nothing lower-cases them.
- `?` gets the next number; `?NNN` sets the counter to at least NNN; named
  variables (`:a`, `@a`, `$a`, `#a`) get a fresh number per occurrence and
  keep `VarName` (binding by name fills all occurrences; observed
  `SELECT :a + :a` = 14 for `:a = 7`).
- A bare column reference written in double quotes sets `Expr.DoubleQuoted`
  (`Tokenizer.IsDoubleQuoted`); `NameResolver` turns it into a string literal
  when no column matches.
- `TRUE`/`FALSE` parse to integer literals 1/0; `CURRENT_DATE` etc. parse to
  zero-arg `Function` exprs; bare `rowid` parses to `ExprKind.Rowid`.
- `IS [NOT] DISTINCT FROM` parses to binary `IS NOT` / `IS`.
- A `CREATE VIEW` is parsed into `CreateTableStmt` with `IsView = true`. A column list
  (`CREATE VIEW v(x, y)`) wraps the body in a CTE named `v columns` with those names.
- `ParseAll` sets each statement's `OriginalSql` to its own source slice
  (trailing whitespace trimmed) when the caller has not set it, so DDL run
  from a multi-statement script stores its real text in the catalog.
- `CONSTRAINT name CHECK (...)` keeps the name in `CheckExpr.Alias`
  (column and table constraints), which `ALTER TABLE ... DROP CONSTRAINT`
  matches and CHECK failures report as `table.name`.
- Foreign-key actions: `ON DELETE|UPDATE` accept the keyword tokens
  (`Parser.IsKeyword`), and `ParseFkActionKind` parses CASCADE, RESTRICT,
  SET NULL, SET DEFAULT and NO ACTION; anything else is a parse error
  (`ForeignKeyClauseTests`).
- Column `DEFAULT` follows SQLite's grammar (`ParseDefaultExpr`): a literal
  or other primary, `+term`, `-term` (`-9223372036854775808` is the integer
  minimum), or `(expr)`. `ColumnDef.DefaultText` keeps the source span
  (`DefaultSourceText`: the text inside the parentheses, trimmed, or the span
  of the tokens), which `SchemaObjectFactory.CreateTable` re-reads from the
  catalog text so `PRAGMA table_info`/`pragma_table_info` report
  `dflt_value` with the original case (`ColumnInfo.DefaultValue`).
- A generated column is one more column constraint (`ParseInlineConstraint` -> `ParseGeneratedColumn`):
  `[GENERATED [ALWAYS]] AS (expr) [VIRTUAL|STORED]`, in any order with the other constraints and
  after `CONSTRAINT name` (`Sql/GeneratedColumnParseDifferentialTests.cs`).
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
`ParseBinaryExpr(minPrec)` with SQLite's table in `GetBinaryOp` (OR 1, AND 2,
NOT 3, `=`/`!=`/IS/IN/LIKE/GLOB/REGEXP/MATCH/BETWEEN/ISNULL/NOTNULL 4,
`<`/`<=`/`>`/`>=` 5, `& | << >>` 6, `+ -` 7, `* / %` 8, `|| -> ->>` 9), then
`ParseUnary`, `ParsePostfix` (COLLATE), `ParsePrimary`. Prefix `NOT` takes a whole
level-3 expression (`NOT a = 1` is `NOT (a = 1)`); postfix `NOT` starts `NOT NULL`,
`NOT IN`, `NOT BETWEEN`, `NOT LIKE/GLOB/REGEXP` (`ParseNegatedPredicate`).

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

## StatementSerializer contract

`Ast/StatementSerializer.cs` must round-trip: for every SELECT, INSERT,
UPDATE and DELETE the parser accepts, parsing the serialized text gives the
same tree (pinned by `tests/SatsaviDB.Tests/Compiler/StatementSerializerRoundTripTests.cs`,
which compares trees field by field over a corpus). It keeps CAST types,
NOT on LIKE/GLOB/REGEXP/BETWEEN/IN/EXISTS, DISTINCT/FILTER/OVER on calls,
COLLATE, ESCAPE, CTEs (`WITH` ahead of the statement or compound), WINDOW
definitions (frames with EXCLUDE, named windows), every join keyword, VALUES and table-function FROM items,
NULLS FIRST/LAST, LIMIT/OFFSET/WITH TIES, INSERT sources (VALUES, SELECT,
DEFAULT VALUES), upsert and RETURNING, UPDATE FROM/ORDER BY/LIMIT.
Identifiers are quoted only when they are not plain identifiers or are
keywords (`QuoteIdentifier`); reals always carry a `.` or exponent;
negative numbers are parenthesized. `ExprToSql` is also the identity key
for expressions (aggregate de-duplication, HAVING maps, index-expression
matching), so any change to its output changes those keys. Result-column
names come from `ResultColumn.SourceName` (select.md); the round-trip test
ignores that field, like `OriginalSql`. `SelectBranchToSql(branch, ctes)` prefixes a
compound's CTEs to a single branch.

## Process-wide state

- `Tokenizer.Keywords`: static dictionary with ASCII case folding (`SqlIdentifier.Comparer`), read-only.
- `Parser.s_defaultLimits`: static default limits, private, never mutated.
- No other statics. Interning state belongs to the caller's pool.

## Tests

`tests/SatsaviDB.Tests/Compiler/TokenizerStringInterningIntegrationTests.cs`,
`ParserRecordCodecTests.cs`, `CompilerPipelineBoundaryTests.cs`
(parse-error translation), `CompilerConsistencyTests.cs`;
`tests/SatsaviDB.Tests/Sql/ResourceLimitTests.cs` (limits),
`FeatureProbeTests.cs`, `CoreGapProbeTests.cs`, `LexicalAndOperatorDifferentialTests.cs`,
`ValuesClauseDifferentialTests.cs`, `RowValueDifferentialTests.cs`.

## How to change it

- New keyword: add to `Tokenizer.Keywords` and `TokenType`; if it can still
  be a column/table name, add it to `Parser.IsKeywordUsedAsId`. Several
  parser paths compare `TokenType.Id` text instead of keyword token types;
  check both (see known issues). `LIKE`, `GLOB` and `REGEXP` followed by `(`
  parse as function calls (`Parser.IsPatternFunctionCall`), as in SQLite.
- New syntax inside expressions: extend `GetBinaryOp`/`ParsePrimary`, then
  `ExprCompiler.Compile`, `Binder.BindExpression` (or let it throw so the
  fallback path is used), and `StatementSerializer.ExprToSql`, or the syntax
  will be lost inside views and subqueries.
- Add a differential test in `SqliteSemanticDifferentialTests.cs` for any
  SQLite-defined behavior.

## Known issues and risks

Items marked "observed" were reproduced against the built library.

- `StatementSerializer` cannot express what the parser drops (see the
  items below: INSERT alias, CAST type arguments).
- Files written before the precedence fix keep the entries of partial and
  expression indexes whose text relied on the old reading (`WHERE NOT a = 1`,
  `a & 1 << 2`, any `<<`/`>>`); `REINDEX` rebuilds them. `PRAGMA integrity_check`
  does not detect the difference.
- `VACUUM INTO 'f'` parses (`ParseVacuum`) but `SqlStatementCompiler`
  rejects it with "VACUUM INTO is not supported".
- `INDEXED BY name` / `NOT INDEXED` after a FROM table are accepted and
  ignored (`SkipIndexHint`); the index name is not checked.
- `MATCH name` after REFERENCES is not accepted.
- `TryConflictClause` consumes `ON` even when no `CONFLICT` follows.
- Unsupported grammar (parse error, observed or by code): row values in
  `UPDATE ... SET (a, b) = ...`; `x IN table`; multi-word CAST types
  (`DOUBLE PRECISION`); `CREATE VIEW v(cols)`;
  parenthesized joins; multiple upsert clauses;
  aliases on `DELETE`.
- `row IN (SELECT ...)` runs the subquery once per outer row (no set or index).
- A compound's CTEs attach to the rightmost `Select` (`ParseSelect` and
  `ParseWithPrefixed`); consumers must read them from there.
- The `WINDOW` clause is accepted after HAVING (SQLite's position) and, for
  compatibility, after LIMIT.
- Silently dropped: `INSERT INTO t AS alias` alias; schema qualifier in
  `CREATE VIEW`; `CREATE UNIQUE TABLE` accepts and ignores UNIQUE.
- Lexer leniency: `x'zz'` and `x'123'` are accepted (decoded later, invalid
  digits as zero; SQLite: unrecognized token). The BOM check compares three `char`s
  `\xEF\xBB\xBF`, which never matches a decoded `U+FEFF`; Unverified: a
  leading U+FEFF is then lexed as an identifier start (`IsIdStart` accepts
  any char > 0x7F).
