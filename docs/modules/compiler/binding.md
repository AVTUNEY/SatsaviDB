# Binding

**Purpose.** Resolves table and column names of a restricted class of
`Select` statements against `DatabaseSchema` and produces a `BoundSelect`
tree that the logical planner consumes. It is "binder v1": anything it does
not understand throws, and the caller falls back to the legacy SELECT code
generator.

**Folder / namespace.** `src/SatsaviDB/Compiler/Binding/` (`Binder.cs`,
`BoundQuery.cs`), namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Uses `DatabaseSchema`, `TableInfo`, `ColumnInfo`,
`QueryPlanningHelpers.IsIntegerPrimaryKey` (Planning) and
`StatementSerializer.ExprToSql`. Used only by `SelectPlanningPipeline.Plan`
and `PlanWithTrace` (`Compiler/Planning/Core/SelectPlanningPipeline.cs`),
which `PhysicalPlanCompiler.TryCompile` calls inside a
`try/catch (SatsaviException)`.

## Name resolution (`NameResolver`)

Before `NameResolver` runs, `SchemaQualifier.ResolveSearchOrder` (called by `SqlStatementCompiler.Compile`)
writes the schema of every unqualified table found outside main into the AST and binds
`schema.table.column` references ([schema.md](schema.md)); the resolver itself looks tables up by
`SchemaName ?? "main"`.

When a statement contains a CTE, `SchemaQualifier.PrepareCommonTables` runs before both (and again for view bodies,
which are parsed later). It walks the statement with CTE scoping and
- renames a CTE whose name is taken by a catalog table, view or an enclosing CTE to `name (cte)`; every reference in its
  scope is updated and keeps the original name as its alias. Later phases may therefore look names up without scoping;
- orders each WITH list so that a CTE comes after the ones it reads (SQLite allows references to later CTEs) and drops
  CTEs that nothing reads, which SQLite never resolves;
- fails with `circular reference: X` for a cycle, or for a self-reference outside a compound SELECT. A cycle used to
  overflow the stack and end the process.

`NameResolver` knows the columns of views (`DerivedTableColumns.SourceColumns`), so a base-table column the view does not
expose is an error. Unnamed subqueries in a FROM with USING or NATURAL get a name (`NameSourcesJoinedByColumn`), because
the join condition has to refer to them.

`Binding/NameResolver.cs` validates every column reference before code
generation, the way SQLite's resolver does, and is the only place that
raises "no such column: X", "no such column: T.X", "ambiguous column name:
X" and "table T has no column named X" (INSERT column list). It does not
rewrite references; code generation still resolves them its own way.

- Called first in `SqlStatementCompiler.Compile`, so every prepare
  (including trigger bodies and each statement of a
  `SatsaviCommand.TryExecuteScriptNonQuery` script, just before it runs)
  goes through it. Runtime re-prepares through
  `SatsaviConnection.GetOrPrepareSubquery` (serialized subqueries, compound
  branches) pass `reportNameErrors: false` because their outer scope is
  gone; they get the rewrites but no errors. Running it twice on one AST
  is harmless (EXPLAIN compiles its inner statement again).
- Covers SELECT (all clauses, subqueries, CTEs, compound branches), INSERT
  (column list, VALUES, SELECT source, upsert, RETURNING), UPDATE, DELETE,
  CREATE TABLE ... AS SELECT and EXPLAIN. CREATE VIEW is not checked
  (SQLite checks a view when it is used).
- Window clauses are expanded per SELECT by `WindowSpecResolver`: `OVER w` copies
  the definition, `OVER (w ...)` and `WINDOW b AS (a ...)` inherit PARTITION BY and
  ORDER BY and may add ORDER BY and a frame. Unknown names, overridden clauses and
  a RANGE offset without exactly one ORDER BY term fail with SQLite's messages.
  `Select.WindowDefs` is `null` afterwards.
- Scopes chain outward for correlated references. Unqualified names count
  matches over the sources of one scope; more than one is ambiguous. Result
  aliases are visible in WHERE, GROUP BY, HAVING and ORDER BY after columns;
  a bare ORDER BY identifier equal to an alias is accepted first. Any other
  alias reference is replaced by a copy of the aliased expression
  (`NameResolver.ReplaceAlias`), as SQLite does.
- Every column that belongs to one known source is qualified with that source's name
  (`QualifyReference`), so planner rewrites and text comparisons see one spelling.
  Skipped when another source in between has the same name. Unnamed subqueries get
  the name `(subquery-N)`. Code that names results uses `StatementSerializer.ResultName`;
  code that compares with index expressions uses `ExpressionText.WithinTable`.
- `OuterAggregates.Separate` handles an aggregate in a subquery that reads only outer
  columns: it belongs to the outer SELECT, which becomes a subquery
  (`__outer_aggregates`) that computes it. In WHERE, GROUP BY, UPDATE and DELETE it fails
  with `misuse of aggregate`.
- Sources with unknown column lists are "open" and accept any name: views,
  FTS5/R-tree/fts5vocab tables, table-valued functions, VALUES, missing
  tables (code generation reports those), and subqueries/CTEs whose output
  names cannot be derived. `rowid`/`oid`/`_rowid_` need a source with a rowid; two such sources are ambiguous. The parser turns an
  unqualified `rowid` into `ExprKind.Rowid`; `NameResolver.ResolveExpr` changes it back to a column reference
  when a source in scope has a real column named `rowid` (`HasRealRowidColumn`), as SQLite prefers real columns.
- `new`/`old` (when `DatabaseSchema.TriggerTableInfo` is set) and `excluded`
  (upsert) are qualified-only sources.
- `USING (cols)` and `NATURAL` joins are rewritten in place
  (`RewriteJoinConstraints`): `JoinOn` gets `left.c = right.c` for each
  shared column (left = first earlier source with the column), `JoinUsing`
  and the `Natural` flag are cleared. Unqualified references to a shared
  column are qualified with the left source (`COALESCE(left.c, right.c)` for
  RIGHT/FULL joins), and a bare `*` is expanded to explicit columns with the
  right-hand copies omitted (`ExpandStarOverCoalescedJoins`), as SQLite lists
  them. Needs named sources with known columns; otherwise the join is left
  untouched. Missing USING columns fail with "cannot join using column X -
  column not present in both tables". The rewrite also runs (without errors)
  for runtime re-prepares and on `CREATE VIEW` before the view SQL is
  serialized.
- FTS5 tables keep a hidden first column named after the table (the
  `docs MATCH` operand; content records store it as NULL, see
  virtual-tables.md). `NameResolver.VirtualTables.cs` hides it the way
  SQLite does: `*` and `docs.*` over an FTS5 source become explicit user
  columns (`ExpandStarOverFtsTables`; other sources become `alias.*`; left
  untouched when a source has no name or a USING/NATURAL join is involved),
  and an INSERT without a column list gets the user columns as its list
  (`BindFtsInsertColumns`), failing with "table X has N columns but M
  values were supplied" when a VALUES row has the wrong length.
- An unresolved bare identifier written in double quotes becomes a string
  literal (`Expr.DoubleQuoted`, SQLite's default DQS behaviour); the AST is
  rewritten in place.

## Invariants

- A view is resolved with errors when a statement reads it (`NameResolver.CheckViewDefinition`): unknown columns, circular
  views and a wrong number of column names fail. `QueryOptimizer` resolves a view again before it inlines its text.
- CREATE TABLE resolves CHECK expressions and rejects non-constant defaults (`CheckTableDefinition`); loading an existing
  file does not.
- ON may not read a later table when its join, or a later RIGHT or FULL JOIN, is an outer join (`JoinConditionOrder`).

- Binder failures are signalled only by `SatsaviException` with a message
  starting `binder failure:` or `binder invariant validation failure:`;
  `PhysicalPlanCompiler.TryCompile` turns that into a rejection reason and
  falls back. Throwing any other exception type would escape the fallback.
- Every bound `Column` expression has a non-null `BoundColumn` whose
  `ColumnIndex` is inside the table's column list, except the hidden rowid
  (`ColumnIndex == -1`, `BoundColumn.IsHiddenRowid`). Enforced by
  `BoundQueryValidator.Validate` at the end of `BindSelect`.
- At least one FROM item and one projection (`BoundQueryValidator.Validate`).
- Binding names are unique per scope (`BindingScope.AddTable` throws on a
  duplicate alias or table name). A table that has an alias is also
  reachable by its real name unless that name is taken.
- Rowid aliases `rowid`, `_rowid_`, `oid` resolve to the INTEGER PRIMARY
  KEY column when there is one, else to the shared hidden rowid column;
  never for `WITHOUT ROWID` tables (`BindingScope.TryResolveRowidAlias`).
- Unqualified names that match columns in two tables throw
  "ambiguous column" (`BindingScope.ResolveColumn`).

## Key types

| Type | File | Role |
|---|---|---|
| `Binder` | `Binding/Binder.cs` | `BindSelect(Select)`; binds FROM, projection, WHERE, GROUP BY, HAVING, ORDER BY, LIMIT/OFFSET, then collects aggregates |
| `BoundSelect` | `Binding/BoundQuery.cs` | Bound query: `From`, `Projections`, `GroupBy`, `Aggregates`, `OrderBy`, `Where`, `Having`, `Limit`, `Offset`, `Distinct` |
| `BoundTable` | `Binding/BoundQuery.cs` | One FROM item; `SourceIndex`, `JoinType`, `JoinPredicate`, `BindingName` |
| `BoundColumn` | `Binding/BoundQuery.cs` | Resolved column with index, type name, nullability |
| `BoundExpression` | `Binding/BoundQuery.cs` | `Kind` (Literal, Column, Unary, Binary, Function, Star), `Args`, original `Source` Expr |
| `BindingScope` | `Binding/BoundQuery.cs` | Name resolution for tables and columns |
| `BoundQueryValidator` | `Binding/BoundQuery.cs` | Post-bind invariant checks |

## Flow

1. `BindFrom`: every FROM item must be a plain table name
   (`SubSelect`, `ValuesList`, `FuncName` throw). Schema defaults to `main`.
   Then binds each `FromItem.JoinOn` with the full scope.
2. `BindProjection`: `*` and `t.*` expand to all columns
   (`ExpandStar`); other columns are bound and named by alias, column name,
   expression name, or `expr`.
3. WHERE, GROUP BY, HAVING, ORDER BY, LIMIT, OFFSET are bound in that order
   with the same scope; output aliases are not visible (ORDER BY alias
   resolution happens earlier in Planning,
   `PhysicalPlanCompiler.ResolveOrderByOutputReferences`).
4. `CollectAggregates` walks projections, HAVING and ORDER BY and records
   calls whose name is in `SqlCompilerUtilities.AggNames` and that have no
   `OVER`, de-duplicated by `ContainsSameSource`.

Supported expression kinds (`BindExpression`): literals, variables (bound
as a `Literal` with no value, name `?N` or the variable name), columns,
rowid, `*`, unary, `IS [NOT] NULL`, binary, BETWEEN, IN list, functions,
LIKE/GLOB/REGEXP, CASE. Anything else (`Cast`, `Subquery`, `Exists`,
`In_Select`, `Raise`) throws "unsupported expression kind". For CASE the
operand (`LeftExpr`) and a function `FILTER` are appended to `Args`.

## Process-wide state

`BindingScope.HiddenRowidColumn` is a single static `ColumnInfo` shared by
every connection and returned from `CreateHiddenRowidColumn`. `ColumnInfo`
has public mutable fields; nothing in this folder mutates it, and it must
stay that way. No other static or cached state.

## Tests

`tests/SatsaviDB.Tests/Compiler/BinderTests.cs`,
`SelectPipelineTests.cs`, `CompilerPipelineBoundaryTests.cs`,
`LogicalPlanBuilderTests.cs` (bind-then-plan cases).

## How to change it

- To make a new expression kind eligible for the logical path: add a case
  in `Binder.BindExpression`, make sure `LogicalPredicatePushdown`,
  `LogicalProjectionPruner` and `LogicalPhysicalPlanBuilder` handle its
  columns via `Args`, add a `BinderTests` case, and keep the fallback
  behavior identical (differential test in
  `tests/SatsaviDB.Tests/Sql/SqliteSemanticDifferentialTests.cs`).
- To support a new FROM item kind, extend `BindFrom` and
  `LogicalPlanBuilder.BuildFrom` together.

## Known issues and risks

- `BindFrom` binds only `FromItem.JoinOn`; it relies on `NameResolver`
  having rewritten `USING`/`NATURAL` into `JoinOn` (see above).
- `ContainsSameSource` compares aggregates by `StatementSerializer.ExprToSql`
  text; that text keeps DISTINCT and FILTER, so `COUNT(DISTINCT a)` and
  `COUNT(a)` are separate entries.
- Variables are bound as `Literal` with `LiteralValue = null`; Unverified:
  any logical rule that treats `Literal` as a constant NULL would be wrong
  for parameters.
- `BoundColumn.Nullable` is `!NotNull && !PrimaryKey`, which is wrong for a
  non-INTEGER PRIMARY KEY on a rowid table (SQLite allows NULL there).
