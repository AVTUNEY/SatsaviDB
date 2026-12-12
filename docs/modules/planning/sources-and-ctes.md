# Sources: VALUES, table-valued functions, subqueries, views and CTEs

**Purpose.** Opens or materialises every FROM item that is not a plain b-tree scan: `VALUES` lists, table-valued functions (TVFs), derived tables, views, CTEs (including recursive ones), and R-tree/FTS5 virtual tables. Tier 1 has single-source projection emitters; tier 2 materialises sources into ephemeral cursors before the main loop.

**Folder / namespace.** `src/SatsaviDB/Compiler/Planning/Sources/`, namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Used by `PhysicalPlanCompiler.TryCompile` and `PhysicalSelectCompiler.EmitSelect`. Uses `MetadataCompiler.MakeSubSelectTableInfo`/`MakeStubTable`, `StatementSerializer` (SQL text round-trip), `Parser` (views), runtime opcodes `OpenEphemeral`, `SubQueryEval`, `TvfOpen`, and R-tree filter emission (`EmitRTreeFilterIfNeeded`). `SetupDmlCtes` is also called by DML compilers.

## Key types

| Type / method | File | Role |
|---|---|---|
| `TryCompileValuesSourceProjection` | `PhysicalPlanCompiler.ValuesSource.cs` | Tier 1: `SELECT ... FROM (VALUES ...)` materialised then projected |
| `TryCompileTableValuedFunctionCountStar`, `TryCompileTableValuedFunctionProjection` | `PhysicalPlanCompiler.TableValuedFunctionSource.cs` | Tier 1: only `json_each`, `json_tree`, `jsonb_each`, `jsonb_tree`, `generate_series`, `pragma_table_info`, `pragma_table_xinfo` (`IsSupportedPhysicalTableValuedFunction`) |
| `TryCompileSubquerySourceProjection` | `PhysicalPlanCompiler.SubquerySource.cs` | Tier 1: projection over one derived table |
| `TryCompileConstantDerivedTableProjection` | `CodeGeneration/PhysicalPlanCompiler.ConstantRow.cs` | Tier 1: derived table of constants, no cursor |
| `PreparePhysicalSources` / `PhysicalSourceSetup` | `PhysicalSelectCompiler.SourceSetup.cs` | Tier 2: assigns cursors, registers tables in `CompileContext`, queues opens |
| `MaterializePhysicalSources` | `PhysicalSelectCompiler.SourceMaterialization.cs` | Tier 2: opens tables, fills VALUES, records TVF args, emits `SubQueryEval` for derived tables and views |
| `MaterializePhysicalCtes`, `RewriteCteSourceCursors` | `PhysicalSelectCompiler.CteMaterialization.cs` | Tier 2: CTEs into ephemeral cursors |
| `CompileRecursiveCte`, `TryCompileRecursiveCounter*`, `SetupDmlCtes` | `PhysicalSelectCompiler.Compiler.Cte.cs` | Recursive CTE loop, arithmetic fast paths, DML CTEs |
| `EmitRTreeFilterIfNeeded`, `ExtractRTreeBounds` | `PhysicalSelectCompiler.Compiler.RTree.cs` | Push numeric bounds from WHERE into an R-tree cursor |

## Flow (tier 2)

1. `PreparePhysicalSources` walks `sel.From` in order and gives each item a cursor and end label:
   - VALUES -> synthetic `TableInfo` (`column1..N` unless `ValuesColumns`), queued in `PendingValues`.
   - Name that matches a CTE in `sel.Ctes` -> stub table, no open (wired later).
   - View (`table.IsView` with `ViewSql`) -> `ViewSql` is re-parsed with `Parser.ParseSelect` on every compile and queued as a sub-select.
   - The `TableInfo` of a view or derived table comes from `MetadataCompiler.MakeSubSelectTableInfo` with the schema and the visible CTEs, so `*` and `alias.*` in its body expand to the current columns of the sources (`DerivedTableColumns.OutputNames`, USING/NATURAL columns once). `TryCompileSubquerySourceProjection` rejects derived tables whose result columns contain a star (`HasStarColumn`).
   - Unknown table -> `SatsaviException("no such table: ...")`.
   - Derived table -> queued in `PendingSubSelects`. TVF -> `PendingTvfs`.
2. `EmitSelect` jumps past the `Init`, emits `Transaction`, then `MaterializePhysicalCtes`, then `MaterializePhysicalSources`.
3. Non-recursive CTE: `OpenEphemeral`, serialise the body with `StatementSerializer.SelectToSql` with the earlier CTEs merged into its own list (`SqlReading`), emit `SubQueryEval cursor, sql`, then `RewriteCteSourceCursors` repoints the first stub entry (transient, no columns) whose table name is the CTE name; every further reader gets its own cursor over the same rows (`OpenDup`). Sharing one cursor joined the CTE only with itself.
4. Recursive CTE (`UNION ALL` or `UNION`, `Prior != null`, step FROM references the CTE): `CompileRecursiveCte` opens an ephemeral cursor for the CTE and compiles the step inline in the same program. The seed is also inlined when it is one plain scan of b-tree tables (`CanScanRecursiveSeedDirectly`); any other seed (several UNION branches, VALUES, aggregates, DISTINCT, ORDER BY/LIMIT, joins with ON, derived tables, other CTEs) runs through `SubQueryEval` into the CTE cursor (`EmitRecursiveSeedQuery`). `UNION` keeps a set of row keys (`EmitSkipKnownRow`) for the seed and every step. Each other source of the step is a nested loop (`RecursiveJoinLoop`, LEFT JOIN emits its NULL row); CTEs, views and subqueries are evaluated once into their own ephemeral cursor (`EmitOpenRecursiveTermSource`). Subqueries in the step see only the CTEs before this one (`EarlierCtes`): including the CTE itself recursed without end. RIGHT and FULL JOIN in the step are rejected.
5. Derived tables and views: `SubQueryEval` with re-serialised SQL; derived tables get the SELECT's CTEs prepended (`ExprCompiler.MergeVisibleCtes`), views do not. At run time `VdbeExecutor.GetOrPrepareStatement` compiles that SQL through `SatsaviConnection.GetOrPrepareSubquery` (no plan cache) and keeps it per executor frame.
6. TVFs inside joins are opened per outer row in the join loop (`TvfOpen` with freshly compiled args), see [joins.md](joins.md).

Before any of this, `QueryOptimizer` may already have inlined a single-use CTE or flattened a simple derived table into the outer query ([access-paths.md](access-paths.md)).

### Recursive counter fast paths
`TryCompileRecursiveCounterMax`, `...Sum`, `...Projection` run first in `EmitSelect`. They match `WITH RECURSIVE c(x) AS (SELECT <int> UNION ALL SELECT x + <int> FROM c WHERE x < | <= <int>)` with exactly one CTE and an outer `SELECT max(x)`, a sum (`TryGetRecursiveCounterSumKind`, plain or squared), or a plain projection, and compute the answer at compile time (`TryComputeRecursiveCounterMax`, `TryComputeRecursiveCounterSum` with `BigInteger` and range checks).

## Invariants

- CTE names are unique within a statement and never equal a catalog table: `SchemaQualifier.PrepareCommonTables` ([binding.md](../compiler/binding.md)) renames them first, so merging CTE lists cannot capture a name.
- The columns of a source carry the affinity and collation of the expression behind them (`ResultAffinities`, `ResultCollations`), also through `*`, views, CTEs and nested subqueries (`DerivedTableColumns.TryLocateColumn`).
- A column that cannot be resolved while compiling is an error (`no such column`). It used to read column 0 of cursor 0.
- Every source contributes exactly one `(cursor, endLabel)` to `CursorMap`, in FROM order; join code indexes `sel.From[i]` and `cursorMap[i]` in parallel.
- Derived tables, views and CTE bodies are compiled as separate statements from SQL text. Expression subqueries receive outer columns and parameters as bound variables (`CorrelatedSubqueryBinder`, [expressions.md](../compiler/expressions.md)) and see the SELECT's CTEs through `CompileContext.VisibleCtes`. The serialiser must round-trip every construct they contain.

## Process-wide state

None in this folder.

## Tests

`Sql/DerivedTableShadowingDifferentialTests.cs`, `Sql/DerivedTableJoinDifferentialTests.cs`, `Sql/SubqueryTests.cs`, `Compiler/QueryOptimizationTests.cs` (CTE inlining, recursive CTE), `Sql/WindowTests.cs` (recursive CTE inputs), `Sql/VirtualTableTests.cs`, `Sql/JsonStreamingCursorTests.cs`, `Sql/FtsIndexTests.cs`, `Compiler/PhysicalPlanCompilerTests.cs` (VALUES, TVF, constant derived tables).

## How to change it

- New TVF in tier 1: add it to `IsSupportedPhysicalTableValuedFunction` and `TryBuildSupportedTableValuedFunctionTable`; tier 2 handles any TVF the runtime knows.
- New source kind: extend `PreparePhysicalSources` and `MaterializePhysicalSources`, `SelectPlanBuilder.BuildPhysicalSource`, and `PlanInvariantValidator.CollectOuterJoinKinds`.
- If you add syntax that can appear inside a derived table or CTE, make sure `StatementSerializer.SelectToSql` emits it, or the materialised copy will silently differ.

## Known issues and risks

All reproduced with the Release build unless marked.
- **Recursive CTE LIMIT.** The counter fast paths decline when either part has LIMIT, OFFSET or ORDER BY, and `CompileRecursiveCte` stops adding rows once a non-negative integer-literal LIMIT is reached (seed included). OFFSET and non-literal LIMIT on a recursive CTE are still ignored.
- **Counter overflow.** `TryComputeRecursiveCounterMax` computes the last value in 128-bit arithmetic and declines when it leaves the int64 range; the general loop then produces the REAL value SQLite produces (integer `+` overflow becomes REAL). Comparisons between an integer and a REAL are exact (`VdbeMem.CompareIntegerToReal`), so `max(x)` over a mix returns the REAL like SQLite.
- **Alias shadowing a CTE.** `WITH x AS (SELECT 1 AS a) SELECT x.a FROM t AS x` returns 1 (from the CTE) instead of t's value: `RewriteCteSourceCursors` matches on alias as well as table name.
- **Endless recursion.** The CTE is materialized before the outer query reads it. Only a plain `SELECT ... FROM cte LIMIT n` passes its limit in (`RowsReadFromCte`); any other endless recursion runs until the memory budget (PLAN W5.81).
- **Inlined CTE referenced elsewhere** fails with "no such table" ([access-paths.md](access-paths.md)).
- **Per-compile view parsing and runtime subquery compilation.** Views are re-parsed on each tier-2 compile, and every derived table/CTE body is compiled again per execution frame outside the plan cache. Performance only.
