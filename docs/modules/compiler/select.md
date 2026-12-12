# Select folder: compound SELECT and facades

**Purpose.** Code generation for compound selects (`UNION`, `UNION ALL`,
`INTERSECT`, `EXCEPT`) when the physical planner does not handle them,
plus three small helpers: the `SelectCompiler` facade, `SelectNormalizer`,
and the window-name dictionary pool. Simple SELECT planning and code
generation are in `Compiler/Planning/` (separate doc).

**Folder / namespace.** `src/SatsaviDB/Compiler/Select/`
(`CompoundSelectCompiler.cs`, `CompoundOrdering.cs`, `ResultCollations.cs`,
`NullsOrdering.cs`, `LimitedAggregate.cs`, `SelectCompilerFacade.cs`,
`SelectQueryNormalizer.cs`, `WindowDictionaryPool.cs`), namespace
`SatsaviDB.Compiler`.

**Depends on / used by.** Uses `ExprCompiler`, `CompileContext`,
`StatementSerializer`, `DatabaseSchema`, `SortMetadata`,
`SqlCompilerUtilities.TryGetTopKRowCount`, `PhysicalSelectCompiler`
helpers, and `Infrastructure/Memory/ObjectPool`. `CompoundSelectCompiler`
is called from `PhysicalPlanCompiler.Compile` and `CompileFallback`
(Planning) when `Select.Prior != null` and the planner rejected the query.
`SelectNormalizer` is called from `PhysicalPlanCompiler.TryCompile`.
`WindowDictionaryPool` is used by
`WindowSpecResolver` (binding.md).

## Invariants

- A compound is a linked list: the `Select` handed in is the rightmost
  branch; `Prior` points left; each branch's `CompoundOp` says how it joins
  the result so far. `CompileCompound` reverses the list into `branches`.
- ORDER BY, LIMIT and OFFSET of the compound are read from the rightmost
  branch only. The general path temporarily nulls them on the rightmost
  `Select` while serializing branches and restores them afterwards
  (the AST is mutated in place during compilation).
- Every branch must produce as many columns as the one before it
  (`EnsureSameColumnCounts`, `*` expanded with `DerivedTableColumns`); a
  mismatch fails at prepare with SQLite's message (`SELECTs to the left and
  right of UNION ALL do not have the same number of result columns`). Output
  column names come from the first branch (see result column names below).
- Equal rows with different representations (`12` and `12.0`) keep SQLite's
  choice. Without ORDER BY SQLite builds an ephemeral index, so the last
  inserted row wins for UNION and the first branch for INTERSECT/EXCEPT
  (its last duplicate). With ORDER BY SQLite merges sorted branches, so the
  first row of a branch wins within it and a later branch replaces an
  earlier one for UNION. The general path follows both:
  `VdbeExecutor.AddDistinctCompoundRow` replaces an equal row when its bytes
  differ (`EphemeralRecordArena.ReplaceRecord`, `EphemeralRowList.ReplaceTracked`),
  and `SubQueryEval` P2 bit `VdbeExecutor.CompoundKeepsFirstPerBranch`
  (set when the compound has ORDER BY) limits that to rows of earlier
  branches, each replaced once. Rows a UNION branch dedups out of the
  accumulated list move into the new list, which then owns them; the old
  list is cleared without returning them to the pool.
- The number and names of output columns come from the first branch with `*`
  expanded (`CompoundSelectCompiler.OutputNames`).
- ORDER BY terms (`CompoundOrdering`): an ordinal, an output name, or an
  expression equal to a result column of any branch, leftmost first; anything
  else fails with SQLite's "ORDER BY term ..." messages. The collation is the
  term's COLLATE, else the collation of the leftmost branch that has one
  (`ResultCollations`; a plain column always has one). Reversed NULL placement
  adds an `IS NULL` sort key.
- A plain SELECT has no NULLS FIRST/LAST after parsing: `NullsOrdering.Expand`
  turns `x NULLS LAST` into `x IS NULL, x` and `x DESC NULLS FIRST` into
  `x IS NULL DESC, x DESC`, resolving ordinals and aliases first. An ordinal over
  `*` waits for `SelectNormalizer.ResolveOrdinalsOverStar`.
- An aggregate without GROUP BY returns one row, which the aggregate emitters
  produce without reading LIMIT. `LimitedAggregate.Separate` drops a LIMIT that
  keeps the row and otherwise moves LIMIT/OFFSET to an outer SELECT.
- Derived tables, views and CTEs give their columns the collation of the
  defining expression (`ResultCollations`, `MetadataCompiler.ApplyResultTypes`).

- Every branch is serialized with the compound's CTEs
  (`StatementSerializer.SelectBranchToSql(branch, rightmost.Ctes)`), so a
  `WITH` that heads a compound is visible to all branches.
- `CompileStreamingUnion` strips LIMIT/OFFSET from the rightmost branch
  before serializing the branches (they are applied while streaming), opens
  the ephemeral cursor afresh per branch, skips empty branches, and restores
  LIMIT/OFFSET on the AST afterwards. OFFSET is consumed by decrementing a
  register before any row is emitted; all branches exit through one halt
  label.

- Set operations compare each column with the collation of the leftmost branch that has one
  (`SetOperationCollations`). When a column is not BINARY, `OpenEphemeral` carries the codes, the index and
  single-column shortcuts are skipped and rows are kept in `CollatedCompoundRows`.

## Key types

| Type | File | Role |
|---|---|---|
| `CompoundSelectCompiler` | `Select/CompoundSelectCompiler.cs` | Compound code generation with several fast paths |
| `SelectCompiler` | `Select/SelectCompilerFacade.cs` | Compatibility facade; forwards to `SqlStatementCompiler.Compile` (used by tests). It owns no SELECT code generation; that belongs to the physical compiler pipeline |
| `SelectNormalizer` | `Select/SelectQueryNormalizer.cs` | `QueryOptimizer.Optimize`, `PhysicalJoinReorderRules.Apply`, `ComparisonLiteralAffinity.Apply` (all Planning) |
| `DerivedTableColumns` | `Select/DerivedTableColumns.cs` | Output column names of a view, derived table or CTE body with `*` / `alias.*` expanded against the schema, visible CTEs, VALUES and table-valued functions; `null` when a source is unknown. `OutputNameOverrides` gives the top-level names below |
| `WindowDictionaryPool`, `WindowSpecDictionary` | `Select/WindowDictionaryPool.cs` | Pooled `Dictionary<string, WindowSpec>` for named windows |

## Flow (`CompileCompound`)

Fast paths are tried in order; each returns early on success:

1. Only `UNION ALL`, no ORDER BY, no INTERSECT/EXCEPT, every branch has a
   FROM: `TryCompileRowidRangeUnionAll` (rowid ranges over one table), else
   `CompileStreamingUnion` (branches streamed directly, LIMIT/OFFSET
   applied while streaming).
2. Only `UNION`, no ORDER BY: `TryCompileSingleColumnDirectUnionDistinct`.
3. Two branches, `INTERSECT` / `EXCEPT`, no ORDER BY:
   `TryCompileSingleColumnIndexProbeIntersect` /
   `TryCompileSingleColumnIndexProbeExcept` (index probe or bounded scan).
4. General path: open ephemeral cursor 0; for each branch emit
   `Opcode.SubQueryEval` with SQL from
   `StatementSerializer.SelectBranchToSql`. Modes: 1 first branch with
   distinct accumulator, 0 append (UNION ALL), 7 UNION, 5 INTERSECT,
   6 EXCEPT. Then either feed a sorter (`SorterOpen` with `SortMetadata`,
   top-K limit from `TryGetTopKRowCount`) and drain with OFFSET/LIMIT, or
   scan cursor 0 with OFFSET/LIMIT.

## Process-wide state

`WindowDictionaryPool._pool`: static `ObjectPool<WindowSpecDictionary>`
(max 128, backed by a `ConcurrentBag`), shared by all connections and
threads. Key: none (any dictionary). Reset: `WindowSpecDictionary.Reset`
clears it on `Return`; `WindowDictionaryPool.Clear()` empties the pool
(tests). Data can only be seen between `Rent` and `Return`, so nothing
leaks between connections. `ResolveWindowNames` does not return the
dictionary if an exception is thrown (harmless leak, not a correctness
issue). Tested by `tests/SatsaviDB.Tests/Execution/WindowDictionaryPoolTests.cs`.

## Tests

`tests/SatsaviDB.Tests/Sql/CompoundSelectTests.cs`, `WithTiesTests.cs`,
`OrderByNullsAndCollationDifferentialTests.cs`, `CorrelatedSubqueryDifferentialTests.cs`,
`LimitPushdownTests.cs`, `QueryTests.cs`;
`tests/SatsaviDB.Tests/Compiler/SelectPipelineTests.cs`,
`PhysicalPlanCompilerTests.cs` (uses the `SelectCompiler` facade);
`tests/SatsaviDB.Tests/Execution/WindowDictionaryPoolTests.cs`.

## How to change it

- New compound fast path: add a `TryCompile*` method and call it from
  `CompileCompound` before the general path, guarded so that ORDER BY,
  DISTINCT and INTERSECT/EXCEPT cases it does not handle fall through. Add
  a result test in `CompoundSelectTests.cs` and a SQLite differential case.
- Branch SQL comes from `StatementSerializer`; new syntax must keep the
  serializer round-trip test green (parsing.md).

## Known issues and risks

All "observed" items were reproduced with the built library.

- Without ORDER BY, rows come out in insertion order; SQLite returns them
  in its ephemeral index order (sorted). No order is promised either way.
- The general path round-trips branches through SQL text and re-prepares
  them at run time; correlated references from a branch to an outer query
  cannot be resolved there.
- The rightmost `Select` is mutated during compilation (ORDER BY/LIMIT
  nulled and restored); an exception in between leaves the AST modified.
  Unverified: whether any caller reuses the AST after a failed compile.

## Result column names

SQLite names an unaliased result expression by its source text and a column reference by its declared
name. The parser keeps the trimmed text of every result expression that is not a plain column in
`ResultColumn.SourceName` (`Parser.ParseResultColumn`; a `COLLATE` makes it an expression).
`SqlStatementCompiler.Compile` computes `DerivedTableColumns.OutputNameOverrides` before planning (the
planner rewrites and clones the AST) and, when the count matches `Vdbe.NResColumn`, overwrites the names
the code generators chose: the first branch's `SourceName`s, `*` expanded through tables, derived tables,
CTEs and views (view names come from the catalog text, `TableInfo.Sql`, not the serialized `ViewSql`), column
references into a derived source (`DerivedTableColumns.ReferencedName`: the source column's spelling, so
`SELECT aa FROM c` over `WITH c(Aa)` is `Aa`), and `rowid`/`oid`/`_rowid_` in any spelling named after the
INTEGER PRIMARY KEY column, else `rowid`. Derived-table and CTE columns keep a column reference as written
(`SELECT * FROM (SELECT ID FROM t)` is `ID`), view columns resolve it to the declared spelling, as SQLite
does; `SourceName` keeps the text, so `SELECT "a+1" FROM (SELECT a+1 FROM t)` resolves. Every plan is
compiled from the SQL as written (the plan cache key is that exact text), so names keep their case and
whitespace (`Sql/ResultColumnNameDifferentialTests.cs`, `Sql/IdentifierCaseDifferentialTests.cs`).
Derived tables, CTEs (including explicit column lists) and views rename duplicate column names like SQLite's
`sqlite3ColumnsFromExprList` (`DerivedTableColumns.UniqueNames`: strip a `:digits` suffix and append `:1`, `:2`,
... until unique under ASCII case folding; SQLite switches to random suffixes after three collisions), in
`OutputNames`, `MakeSubSelectTableInfo`, view columns and `NameResolver.OutputColumns`; duplicate names used to
make both columns read the same value. RETURNING expands `*` into the table's columns ("RETURNING may not use
"TABLE.*" wildcards" for `t.*`) and names columns like SELECT (`DmlCompiler.ReturningColumnName`; a rowid name
takes the INTEGER PRIMARY KEY's name); its expressions read the row registers (`CompileContext.RowBaseReg`,
`RowRowidReg`). Tests: `Sql/DerivedColumnAndReturningNameDifferentialTests.cs`.
