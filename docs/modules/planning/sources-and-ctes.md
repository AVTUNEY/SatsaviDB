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
| `CompileRecursion`, `TryCompileRecursionReader` | `PhysicalSelectCompiler.Recursion.cs` | Recursive CTE loop, and the program that returns its rows one by one |
| `TryCompileRecursiveCounter*`, `SetupDmlCtes` | `PhysicalSelectCompiler.Compiler.Cte.cs` | Arithmetic fast paths, DML CTEs |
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
4. Recursive CTE (`UNION ALL` or `UNION`, the last part reads the CTE): `SplitRecursion` separates the seed from one or more recursive parts. Rows wait in an ephemeral cursor; `CompileRecursion` takes them one by one and runs every recursive part on each. Without ORDER BY they are taken in insertion order (`EmitRecursionInSteps`, `EphSeekFrom`); with ORDER BY the opcode `EphTakeNext` takes the smallest waiting row (`RecursionQueue`; sort keys are stored after the columns, ties in insertion order). `UNION` keeps a set of row keys (`EmitSkipKnownRow`). LIMIT and OFFSET of the CTE count rows as they are taken; rows skipped by OFFSET still recurse.
   - A SELECT that only filters and projects the CTE (`TryCompileRecursionReader`) returns each row as it is taken. Every other reader runs `SELECT * FROM cte` through `SubQueryEval`, except readers that need all rows anyway (`ReadsEveryRow`) of a CTE without ORDER BY or LIMIT, which run the loop inline.
   - The seed is scanned inline when it is one plain scan of b-tree tables (`CanScanRecursiveSeedDirectly`), else it runs through `SubQueryEval`. Other sources of a recursive part are nested loops (`RecursiveJoinLoop`); CTEs, views and subqueries among them are evaluated once (`EmitOpenRecursiveTermSource`). Subqueries see only the CTEs before this one (`EarlierCtes`). RIGHT and FULL JOIN are rejected.
5. Derived tables and views: `SubQueryEval` with re-serialised SQL; derived tables get the SELECT's CTEs prepended (`ExprCompiler.MergeVisibleCtes`), views do not. At run time `VdbeExecutor.GetOrPrepareStatement` compiles that SQL through `SatsaviConnection.GetOrPrepareSubquery` (no plan cache) and keeps it per executor frame.
   Rows on demand: when the source contains a recursive CTE and the reader may stop early, `SubqueryMode` adds `SubqueryRowsOnDemand`. The cursor then keeps the running statement (`EphemeralCursorStore.PendingRows`) and reads a row only when `Rewind` or `Next` needs it (`HasEphemeralRow`); anything that needs the row count or the row list reads the rest first. This is what ends `WITH RECURSIVE` without a WHERE under an outer LIMIT or EXISTS.
   A CTE that FROM does not name directly is not evaluated by this SELECT; subqueries that use it carry their own copy.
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
- **Counter overflow.** `TryComputeRecursiveCounterMax` computes the last value in 128-bit arithmetic and declines when it leaves the int64 range; the general loop then produces the REAL value SQLite produces (integer `+` overflow becomes REAL). Comparisons between an integer and a REAL are exact (`VdbeMem.CompareIntegerToReal`), so `max(x)` over a mix returns the REAL like SQLite.
- **Inlined CTE referenced elsewhere** fails with "no such table" ([access-paths.md](access-paths.md)).
- **Counter fast paths** decline when either part has LIMIT, OFFSET or ORDER BY.
- **Per-compile view parsing and runtime subquery compilation.** Views are re-parsed on each tier-2 compile, and every derived table/CTE body is compiled again per execution frame outside the plan cache. Performance only.
