# Expression compiler

**Purpose.** Compiles one AST `Expr` into VDBE instructions that leave the
value in a target register (`ExprCompiler.Compile`), plus jump-form
predicates for WHERE loops (`TryEmitJumpIfFalse`, `TryEmitJumpIfTrue`),
column-cached predicate evaluation, inlined correlated subqueries and window
function reads. It defines the engine's NULL, comparison, collation and CAST
behavior at code-generation time.

**Folder / namespace.** `src/SatsaviDB/Compiler/Expressions/`
(`ExprCompiler.cs`, `ExprCompiler.BinaryOps.cs`,
`ExprCompiler.Subqueries.cs`, `ExprCompiler.Aggregates.cs`), namespace
`SatsaviDB.Compiler`. `CompileContext` (partial) is declared in
`ExprCompiler.cs` and `ExprCompiler.BinaryOps.cs`.

**Depends on / used by.** Uses `VdbeBuilder`, `Opcode`, `Mem`,
`DatabaseSchema`, `StatementSerializer`, `QueryPlanningHelpers`. Used by
every statement compiler and by Planning's SELECT emitters.

## Invariants

- A correlated subquery with no usable equality index scans the inner table inside the parent VDBE
  (`ExprCompiler.Subqueries`), because a detached statement compiled from serialized SQL cannot read
  outer-row columns.

- `Compile(expr, targetReg, ctx)` always writes `targetReg` and returns it;
  temporaries come from `ctx.AllocTemp` (never freed).
- Comparisons (`=`, `!=`, `<`, `<=`, `>`, `>=`) yield NULL if either side is
  NULL, else 0/1 (`EmitComparison`). UNKNOWN is not false: it matters when
  the result feeds NOT, AND, OR or CASE, or is projected as a value. `IS`/`IS NOT` never yield NULL
  (`EmitIsComparison`). `AND`/`OR` use `Opcode.And`/`Opcode.Or` on fully
  evaluated operands (no short-circuit in value form).
- Simple `CASE x WHEN y` uses `=` semantics: a NULL operand or WHEN value
  never matches (`CompileCase` jumps past the branch on `IsNull` before `Ne`).
- `IN (list)`: NULL lhs -> NULL; match -> 1 (0 if NOT); no match with a NULL
  in the list -> NULL; else 0 (1 if NOT). Lists of 4 or more constants build
  an ephemeral set once per statement (`EphAdd`/`EphHas`), otherwise a chain
  of `Eq` jumps.
- `BETWEEN` evaluates x once and returns `(x >= lo) AND (x <= hi)`, negated
  for NOT BETWEEN.
- Comparison affinity follows SQLite (`ExprCompiler.Affinity.cs`).
  `ExpressionAffinity`: a column has its column affinity (derived-table, view
  and CTE columns carry the affinity of their defining expression in
  `ColumnInfo.ResultAffinity`, leftmost compound branch first, none for `*`),
  rowid INTEGER, CAST its type, a scalar subquery its first result column,
  `likely`/`unlikely`/`likelihood` their argument; everything else (literals,
  parameters, arithmetic, `+x`) has none. `ComparisonAffinity`: two operands
  with affinity give NUMERIC if either is numeric, else none; one operand with
  affinity gives its affinity. TEXT or NUMERIC is stored in the compare
  opcode's P5 (mask `VdbeExecutor.ComparisonAffinityMask`, like SQLite) and
  `VdbeMem.CompareWithAffinity` converts copies of the operands (registers are
  never changed): NUMERIC turns whole numeric text into a number, TEXT
  stringifies a number compared with text. Every comparison form uses it,
  including IS, BETWEEN, `CASE x WHEN`, the jump forms and the column-cache
  forms. `x IN (list)` uses the left operand's affinity only (`InListAffinity`),
  also for one element; the constant-set path converts the set values and the
  probe with `Opcode.Affinity`. `x IN (SELECT ...)` combines the left operand
  and the subquery column (`InSelectAffinity`); the affinity travels in the
  `SubQueryEval` mode (`InSubqueryMode`, bits 8+) and the executor converts
  each subquery value before keying the set (`InSubqueryKey`). Set keys
  (`MemToString`) treat an integral REAL as the equal integer.
- Index probes inside inlined subqueries (`TryExtractInnerEqOuter`) are used
  only when the index column can serve the comparison affinity
  (`IndexColumnServesComparison`, SQLite's `sqlite3IndexAffinityOk`), and the
  probe key is converted (`CompileProbeKey`). A parameter compared with a
  column carries `Expr.ComparisonAffinity` (set by `ComparisonLiteralAffinity`,
  access-paths.md) and `Opcode.Variable` is followed by `Opcode.Affinity`.
- Comparison collation follows SQLite (`ComparisonCollation`): explicit
  `COLLATE` on the left, then on the right, then the left column's
  collation (BINARY when it declares none), then the right column's. A
  non-BINARY result is attached to the compare opcode as a `P4Type.Static`
  string and used by `VdbeMem.Compare` for text only (NOCASE: ASCII case
  folding; RTRIM: trailing spaces ignored). `=`, `<>`, `<`..`>=`, `IS`,
  BETWEEN (per bound), `CASE x WHEN` and the jump forms use it. `x IN (y)`
  is `x = y`; a longer list uses the left operand's collation only
  (`InListCollation`) and falls back from the constant set to an `Eq` chain
  when that collation is not BINARY.
- CAST maps the type name with SQLite's substring rules (`TypeNameToAffinity`
  -> `DeclaredTypeAffinity`) and `Opcode.Cast` applies CAST semantics
  (`VdbeExecutor.CastValue`), not column affinity: INTEGER takes the integer
  prefix of text and saturates reals, REAL takes the numeric prefix, NUMERIC
  gives INTEGER for integral values and 0 for non-numeric text, TEXT/BLOB
  re-tag the bytes.
- Arithmetic (`VdbeExecutor.ArithOp`, `VdbeExecutor.Arithmetic.cs`) follows
  SQLite: text and blob operands use their numeric value (a pure integer is
  INTEGER, otherwise the leading number; no number is 0); integer `+ - *`
  that overflow and `MIN / -1` are computed in REAL; `x / 0` and `x % 0` are
  NULL; `%` on reals works on their int64 values; a NaN result is NULL.
  Unary minus is `0 - x` (`NegateValue`).
- `&`, `|`, `<<`, `>>` and `~` yield NULL for a NULL operand; shifts follow
  SQLite for negative counts (shift the other way) and counts of 64 or more
  (`VdbeExecutor.BitwiseOp`).
- Column reads, in order: trigger `NEW.`/`OLD.` literals from
  `DatabaseSchema.TriggerNewRow/OldRow`; `RowBaseReg` row-in-registers
  (DML); `ColumnReadOverrides`; virtual generated column (recompiled from
  `GeneratedExpr`, then the declared type's storage affinity,
  `CompileVirtualGeneratedColumn`); INTEGER PRIMARY KEY -> `Rowid`; else `Column` through
  `EmitTableColumnRead` (`ExprCompiler.ColumnReads.cs`).
- Column defaults are never applied to stored values. `EmitTableColumnRead`
  attaches the column's constant DEFAULT (literal or negated literal, with the
  declared type's affinity) as `P4Type.Mem`; the executor uses it only when
  the record is shorter than the schema (rows written before
  `ALTER TABLE ADD COLUMN`). A stored NULL reads as NULL. Non-constant
  defaults get no P4. Predicate reads (`CompileForPredicate`) use the same
  helper instead of `FastColumn` for such columns, and DML old-row reads and
  the CREATE INDEX build (`DmlCompiler.*`, `DdlCompiler.CompileCreateIndex`)
  call it too. Defaults for omitted INSERT columns are applied by
  `DmlCompiler.CompileInsert` (statements.md).
- A qualifier names a FROM item by its alias, or by its table name when it has
  no alias (`CompileContext.SourceMatches`, `TryAsInnerCol`, `ReferencesInner`,
  `CorrelatedSubqueryBinder`), so `FROM t x WHERE x.id < t.id` inside a query
  over `t` is correlated. The bare table name of an aliased item is only a
  fallback when nothing else matches.
- A lookup or EXISTS subquery is inlined only when it returns its matching rows
  unchanged (`ReturnsMatchingRowsUnchanged`): no GROUP BY, HAVING, aggregate or
  window function, and a LIMIT/OFFSET that is absent or a literal that keeps the
  first row.
- Subqueries: scalar, EXISTS and IN (SELECT) are either inlined
  (`TryCompileScalarLookupInline`, `TryCompileScalarSumInline`,
  `TryCompileScalarCountInline`, `TryCompileExistsInline`) or emitted as
  `Opcode.SubQueryEval` (`EmitSubqueryEval`). `CorrelatedSubqueryBinder`
  walks the subquery with its own FROM scopes (innermost first) and replaces
  every column that resolves only in the outer `CompileContext.Tables`, and
  every parameter, by `?1..?N`; the AST is restored after serialisation. Output
  columns of derived tables and CTEs are known to the binder
  (`DerivedTableColumns.SourceColumns`), and the bound value keeps the column's
  implicit collation when it decides the comparison (`ImplicitCollationSource`).
  The outer values are compiled into registers and passed as `P3` (first
  register) and `P5` (count); the executor binds them into the nested
  statement's variables on every evaluation and skips its per-frame result
  caches (scalar cache, IN set) when `P5 > 0`. The SELECT's CTEs
  (`CompileContext.VisibleCtes`, set by `MaterializePhysicalCtes`) are merged
  into the subquery's own WITH list (inner definitions shadow outer ones);
  DML CTEs still use `ctx.CtePrefix`. `CompoundSelectCompiler` passes branch
  parameters the same way. The scalar `count(*)` inline falls back to a
  full scan of the inner table inside the parent program when no index fits,
  so correlation stays in one VDBE. IN (SELECT) values are stored
  in the set through `MemToString` in the executor; Unverified how the type
  is kept (observed `1 IN (SELECT '1')` = 0 and `1 IN (SELECT 1.0)` = 1,
  both matching SQLite).
- Function names and argument counts are checked before code generation
  (`NameResolver.CheckFunctionCall`, functions.md); code generation emits
  `Opcode.Function` with the name.

- `TryEmitJumpIfFalse` handles AND and OR completely: an operand without a direct jump is compiled to a register and tested
  (`EmitJumpIfFalse`, `EmitJumpIfTrue`), so a failed attempt never leaves jumps behind. Columns first read in the second half
  of an OR are not added to the caller's column cache, because that code may be skipped.

## Key types

| Type / member | File | Role |
|---|---|---|
| `ExprCompiler.Compile` | `ExprCompiler.cs` | Main switch over `ExprKind` |
| `CompileBinary`, `EmitComparison`, `EmitIsComparison`, `CompileCase` | `ExprCompiler.BinaryOps.cs` | Operators, NULL logic, CASE |
| `TryEmitJumpIfFalse`/`TryEmitJumpIfTrue`, `CompileWithColumnCache`, `CompileForPredicate` | `ExprCompiler.BinaryOps.cs` | Predicate fast paths (integer immediates, scaled integer columns, cached column registers, `FastColumn`) |
| `TryCompileLikePrefix` | `ExprCompiler.cs` | `col LIKE 'abc%'` on text columns -> `Opcode.LikePrefixColumn` |
| `TryCompile*Inline`, `TryEmitExistsJumpIf*` | `ExprCompiler.Subqueries.cs` | Correlated subquery inlining via rowid/index probes |
| `EmitMemLiteral` | `ExprCompiler.Aggregates.cs` | Emits a `Mem` value as a literal opcode |
| `CompileContext` | `ExprCompiler.cs` | Tables in scope `(alias, TableInfo, cursor)`, CTE map, window registers, HAVING maps, hash-join state |
| `HashJoinCompilationState`, `HashJoinInfo` | `ExprCompiler.BinaryOps.cs` | Hash-join registration used by Planning |

## Flow

Planning or a statement compiler builds a `CompileContext` (builder,
schema, `Tables`), registers cursors, then calls `Compile` or the jump
helpers per expression. Window functions are computed by the window emitter
([../planning/windows.md](../planning/windows.md)) and read through
`HavingResultExprMap`; `Compile` rejects any other window call. In
HAVING/aggregate contexts, `HavingResultExprMap`
(by reference) and `HavingResultMap` (by `GetExprSqlKey`, i.e. serialized
SQL) short-circuit to precomputed registers.

## Process-wide state

None static. `CompileContext.ExprSqlKeyCache` is per context (shared with
child contexts created by the copy constructor).

## Tests

`tests/SatsaviDB.Tests/Sql/SqliteSemanticDifferentialTests.cs` (NULL,
DISTINCT, aggregates), `SqliteDifferentialTests.cs`, `QueryTests.cs`,
`SubqueryTests.cs`, `CorrelatedSubqueryDifferentialTests.cs`, `BitwiseOperatorDifferentialTests.cs`,
`FunctionTests.cs`, `WindowTests.cs`, `JoinTests.cs`;
`tests/SatsaviDB.Tests/Compiler/PhysicalPlanCompilerTests.cs`.

## How to change it

- New operator: parser precedence (`Parser.GetBinaryOp`), a case in
  `CompileBinary` (and in `TryEmitJumpIfFalse`/`CanCompileBinaryWithColumnCache`
  if it is a predicate), `StatementSerializer.ExprToSql`, and a differential
  test with NULL operands.
- New expression kind: `ExprKind`, parser, `Compile` switch (the `default`
  silently emits NULL), `StatementSerializer.ExprToSql` (else views and
  subqueries lose it), `Binder.BindExpression` (or let it throw).
- Any SQLite-defined semantics change needs a case in
  `SqliteSemanticDifferentialTests.cs`.

## Comparing expressions

Two expressions are the same when their serialized text matches under `ExpressionText.Same` /
`ExpressionText.Comparer` (`Compiler/Ast/ExpressionText.cs`): ASCII case is folded everywhere except inside string
literals. Never compare or key expression text with `SqlIdentifier`: that merged `v = 'a'` with `v = 'A'` in WHERE,
GROUP BY, HAVING, aggregates, windows and correlated arguments (`Sql/ExpressionIdentityDifferentialTests.cs`).

## Outer columns in subqueries

`CorrelatedSubqueryBinder` replaces an outer column with a parameter. Its affinity and collation travel with it in
`Expr.OuterAffinity` / `OuterCollation`, written after the parameter number in the nested SQL text between U+0001
marks (`OuterColumnMarker`), so they are part of the statement cache key. Copy expressions with `Expr.ShallowCopy`:
field-by-field copies lost these values. A comparison that must convert the inner column hides it from index access
(`ComparisonLiteralAffinity.HideFromIndexes`).

## Known issues and risks

All "observed" items were reproduced with the built library and differ
from SQLite.

- `CompileContext.ResolveColumnFull` still returns `(0, 0, null)` when
  nothing matches. Top-level statements are checked first by `NameResolver`
  (binding.md), so this only matters for SQL that skips it: runtime
  re-prepared subqueries and views. `rowid`/`oid`/`_rowid_` that name no
  real column resolve to the table's rowid first (`TryResolveRowidName`).
- `Opcode.TableAgg` reads records directly, so its spec builders
  (`AggregatePlanner.TryBuildTableAggSpec`, `TryBuildInt64CountSpec`,
  `TryCompileSimpleTableAggregates`) decline columns with a missing-field
  default (`HasMissingFieldDefault`). `PatchRecord` (single-column UPDATE)
  fails on a short record.
- Scope order: inlined subqueries push their table with
  `PushInlineScope`; `ResolveColumn`/`ResolveColumnFull` search those
  entries innermost first, then the remaining tables in FROM order, so the
  inner scope wins (`EXISTS (SELECT 1 FROM t WHERE t.id > 5)` over `t`).
  Bare `rowid` (`ExprKind.Rowid`) and `t.rowid` / `oid` / `_rowid_` that
  name no real column resolve their cursor the same way
  (`CompileContext.TryResolveRowidCursor`).
- A correlated outer column bound into a serialized subquery loses its
  affinity: `(SELECT count(*) FROM (SELECT '1' AS x) WHERE t.n = x)` over an
  INTEGER column `n` finds no row (SQLite applies `n`'s affinity to `x`).
- `WHERE`, `NOT`, `AND`, `OR` and CASE conditions truncate a REAL or text value
  to an integer before testing it, so `WHERE 0.5` is false (SQLite: true).
- Hash join keys do not apply collation; hash and index join probes are
  declined when the equality's collation is not BINARY (`TryGetHashJoinKey`,
  `TryGetIndexJoinProbe`), so those joins stay correct.
- `x IN (SELECT ...)` uses SQLite's collation: an explicit COLLATE on either
  side, else the left column's, else the subquery column's
  (`InSelectCollation`). The code travels in `SubQueryEval` P2 bits 16-17 and
  `EphHas` P5; set keys fold text the same way (`VdbeExecutor.CollatedSetKey`).
  SQLite itself ignores that collation when it probes a BINARY index on the
  left column; this engine does not use indexes for IN (SELECT).
- `MATCH` on a non-FTS operand compiles to constant 1 (observed
  `'a' MATCH 'b'` -> 1). Unknown binary operators and unknown
  `ExprKind`s compile to NULL.
- Blob literals with invalid hex decode to zero nibbles (`CharToHex`
  default 0); odd lengths are left-padded.
- `ExprKind.Star` outside COUNT compiles to NULL. In a result list the
  parser's `t.*` form (`Expr` of kind `Star` with `TableName`) and `*` are
  expanded first (`PhysicalSelectCompiler.ExpandResultColumns`, which
  qualifies every expanded column with its source alias or table name).
- `col LIKE 'abc%'` on a text column compiles to `Opcode.LikePrefixColumn`
  (`TryCompileLikePrefix`, P5 = NOT); it yields NULL for NULL or missing
  fields and for a null row, so the value form matches the function path.
  Non-text values stored in a text column count as no match (SQLite would
  compare their text form).
- Trigger `NEW`/`OLD` values are baked in as literals, so a trigger body is
  recompiled per fired row and the plan cache is bypassed while the trigger
  row fields are set (`SatsaviConnection.Preparation`).
