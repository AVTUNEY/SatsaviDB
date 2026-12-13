# Compiler (front end, DDL/DML, expressions)

**Purpose.** Turns SQL text into a VDBE program (`Vdbe` inside a
`SatsaviStatement`). This folder owns tokenizing, parsing, the AST, the
binder and logical plan used by the SELECT planning pipeline, the in-memory
schema model, the statement compilers (DDL, DML, PRAGMA, TCL, triggers,
metadata), expression code generation, compound SELECT and the FTS index.
SELECT access-path planning and most SELECT code generation live in
`Compiler/Planning/` and are documented separately.

**Folder / namespace.** `src/SatsaviDB/Compiler/**` except `Planning/`.
Everything is `internal` in namespace `SatsaviDB.Compiler`.

**Depends on / used by.** Depends on `Execution` (`VdbeBuilder`, `Opcode`,
`Mem`), `Infrastructure/Caching` (`StringInterningPool`),
`Api/Configuration/SatsaviResourceLimits`, and on `Compiler/Planning`
(`PhysicalPlanCompiler`, `PhysicalSelectCompiler`, `QueryOptimizer`,
`QueryPlanningHelpers`). Called by `Api` (`SatsaviConnection.Preparation.cs`,
`SatsaviCommand.cs`) and, at run time, by the executor (subquery and trigger
SQL is re-prepared through `SatsaviConnection.GetOrPrepareSubquery`).

## Sub-documents

| Doc | Covers |
|---|---|
| [parsing.md](parsing.md) | `Tokenizer`, `Parser.*`, AST, string interning, `StatementSerializer` |
| [binding.md](binding.md) | `Binder`, `BoundQuery.cs` (bound tree, scope, validator) |
| [logical.md](logical.md) | `LogicalPlan`, `LogicalOptimizer`, pushdown, pruning, `LogicalPhysicalPlanBuilder` |
| [schema.md](schema.md) | `DatabaseSchema`, `TableInfo`, `IndexInfo`, triggers, versions, statistics |
| [statements.md](statements.md) | DDL, DML (INSERT/UPSERT/UPDATE/DELETE), PRAGMA, TCL, triggers, metadata |
| [insert.md](insert.md) | INSERT targets, per-row body, rowid allocation, conflict clauses, UPSERT |
| [update.md](update.md) | UPDATE per-row body, rowid changes, conflict clauses, two-pass loops, legacy alias records |
| [constraints-and-triggers.md](constraints-and-triggers.md) | Definition checks, order of constraint checks, upsert clauses, RETURNING, trigger programs |
| [expressions.md](expressions.md) | `ExprCompiler`, `CompileContext`, NULL/affinity/collation, subqueries |
| [select.md](select.md) | `Select/` folder: `CompoundSelectCompiler`, facades, window pool |
| [virtual-tables.md](virtual-tables.md) | `FtsIndex` (FTS5 emulation), `RTreeIndex`, content tables |

## End-to-end pipeline

```
SQL text
  -> Tokenizer (Parsing/Tokenizer.cs)              tokens, optional interning
  -> Parser.ParseOne (Parsing/Parser*.cs)          AST: Statement subclasses (Ast/*.cs)
  -> SqlStatementCompiler.Compile                  NameResolver.Resolve, then dispatch on AST type
       Select  -> PhysicalPlanCompiler.Compile     (Planning, see below)
       others  -> DdlCompiler / DmlCompiler / PragmaCompiler / TclCompiler /
                  TriggerCompiler / MetadataCompiler / inline ATTACH etc.
  -> VdbeBuilder.FinalizeProgram                   SatsaviStatement(vdbe)
```

- `SqlCompilationPipeline` owns the parse-to-code-generation boundary;
  attaching the program to a database and plan-cache policy stay with the
  connection.
- `SqlCompilationPipeline.Compile` = `Parse` + `Generate`. `Parse` wraps
  `SatsaviParseException` into `SatsaviException("Parse error: ...")` with
  the parser's `ResultCode`, and stores `Statement.OriginalSql`. `Generate`
  calls `SqlStatementCompiler.Compile` and sets `Vdbe.ZSql`.
- The connection (`SatsaviConnection.CompileStatement`) calls the pipeline
  with the SQL as written and caches the resulting `Vdbe` in the plan cache
  under that exact text (`SatsaviConnection.BuildPlanCacheKey`), because
  result names keep the statement's spelling and whitespace.
- Identifiers keep their spelling from the tokenizer to the schema and the
  result metadata; every comparison of names folds ASCII letters only
  (`SqlIdentifier`, ADR-0029, see schema.md).
- `SatsaviCommand.TryExecuteScriptNonQuery` bypasses the pipeline: it calls
  `Parser.ParseAll` and `SqlStatementCompiler.Compile` per statement with no
  string pool.

### SELECT hand-off to Planning

`SqlStatementCompiler.Compile` sends every `Select` to
`PhysicalPlanCompiler.Compile` (Planning). That tries special shapes, then
`SelectNormalizer.NormalizeForCompilation` (`Select/SelectQueryNormalizer.cs`,
which calls `QueryOptimizer.Optimize` and `PhysicalJoinReorderRules.Apply`),
then, for simple table projections only, `SelectPlanningPipeline.Plan`:
`Binder.BindSelect` -> `LogicalOptimizer.Optimize` ->
`LogicalPhysicalPlanBuilder.Build`. Any `SatsaviException` from that chain is
caught and the select falls back to `CompoundSelectCompiler.Compile` (when
`Select.Prior != null`) or `PhysicalSelectCompiler.EmitSelect`. So the binder
and logical plan are an optional fast path, not the only route.
`ExplainStmt` goes to `PhysicalSelectCompiler.CompileExplain`.

### Statement dispatch (`SqlStatementCompiler.Compile`)

| AST type | Compiler |
|---|---|
| `Select` | `PhysicalPlanCompiler.Compile` (Planning) |
| `InsertStmt`, `UpdateStmt`, `DeleteStmt` | `DmlCompiler` |
| `CreateTableStmt` (also views), `DropTableStmt`, `CreateIndexStmt`, `DropIndexStmt`, `AlterTableStmt` | `DdlCompiler` |
| `BeginStmt`, `CommitStmt`, `RollbackStmt`, `SavepointStmt`, `ReleaseStmt` | `TclCompiler` |
| `PragmaStmt` | `PragmaCompiler` |
| `CreateTriggerStmt`, `DropTriggerStmt` | `TriggerCompiler` |
| `AnalyzeStmt`, `ReindexStmt`, `CreateVirtualTableStmt` | `MetadataCompiler` |
| `AttachStmt` | inline `CompileAttach` (`Opcode.AttachDb`, P4 `file|||schema`) |
| `DetachStmt`, `VacuumStmt` | inline (`Opcode.DetachDb`, `Opcode.Vacuum`) |
| `ExplainStmt` | `PhysicalSelectCompiler.CompileExplain` |
| anything else | `default:` emits only `Halt` (silent no-op) |

### Where the SQLite-compatibility boundary is

SQLite is the reference dialect (`docs/CODING.md`, `docs/sqlite-compatibility.md`).
In this folder the SQLite-defined surface is: token and keyword set
(`Tokenizer.Keywords`), grammar (`Parser.*`), NULL/three-valued logic and
comparison (`ExprCompiler.EmitComparison`, `EmitIsComparison`, IN/BETWEEN
code in `ExprCompiler.Compile`), CAST affinity (`TypeNameToAffinity`),
collation (`GetCollation`), DDL/DML constraint semantics and PRAGMA output
shapes. Intentional differences: the catalog table is `satsavi_master`
(`DdlCompiler.CompileCreateTable`), and unknown PRAGMAs return an empty
result (`PragmaCompiler` `default:`). Every other mismatch listed in the
sub-docs' "Known issues" is a gap, not a design choice.

## Process-wide state

Static state in scope (details in each sub-doc):

| Field | Holds | Mutated / cleared | Cross-connection risk |
|---|---|---|---|
| `Tokenizer.Keywords` | keyword map | never | none (read-only use) |
| `SqlCompilerUtilities.AggNames` | aggregate function names | never | none (read-only use) |
| `Parser.s_defaultLimits` | default `SatsaviResourceLimits` for parsers built without limits | never (private) | none |
| `BindingScope.HiddenRowidColumn` | shared `ColumnInfo` for hidden rowid | never in this folder | shared mutable object; must stay unmodified |
| `WindowDictionaryPool._pool` | pooled `WindowSpecDictionary` (max 128) | `Reset` clears on `Return`; `Clear()` for tests | only between `Rent` and `Return`; not returned on exception |

All other compiler state is per connection: `SatsaviConnection.Schema`
(`DatabaseSchema`, including `IndexInfo.Entries`, `FtsIndex`,
`RTreeIndex`, trigger row fields) and per compile (`CompileContext`,
`VdbeBuilder`).

## Tests

`tests/SatsaviDB.Tests/Compiler/*` (parser, binder, logical, pipeline
boundary) and `tests/SatsaviDB.Tests/Sql/*` (SQL surface, including
`SqliteDifferentialTests.cs` and `SqliteSemanticDifferentialTests.cs`).
See each sub-doc for the specific files.

## How to change it

- New statement type: AST class in `Ast/`, parse entry in
  `Parser.ParseStatement` (and keyword in `Tokenizer.Keywords` plus
  `Parser.IsKeywordUsedAsId` if it may also be an identifier), a `case` in
  `SqlStatementCompiler.Compile` (otherwise it silently compiles to `Halt`),
  the compiler, and tests in `tests/SatsaviDB.Tests/Sql/` plus a differential
  case in `SqliteSemanticDifferentialTests.cs` when SQLite defines the
  semantics. If the statement can appear in a trigger body, subquery or view,
  also extend `StatementSerializer` (see parsing.md).
- Update `docs/sqlite-compatibility.md` when you fix or add a gap.

## Known issues and risks (cross-cutting)

Highest impact first (all reproduced against the built library; details in
the linked docs):

- A second `CREATE TABLE t` without IF NOT EXISTS succeeds and writes a
  second catalog row; the file then fails to open with "Malformed schema:
  duplicate table" (statements.md).
- Foreign-key `ON DELETE/ON UPDATE` actions fail to parse (parsing.md).

- Subqueries, compound branches, views and trigger bodies are re-serialized
  to SQL with `StatementSerializer` and re-parsed at run time; correlated
  references to an outer query are lost on that path (expressions.md).
- Many statement compilers mutate `DatabaseSchema` at compile time, before
  the program runs (`DdlCompiler.CompileCreateTable`, `TriggerCompiler.Compile`,
  `DdlCompiler.CompileAlterTable`), after their validation. A failing or
  rolled-back DDL statement reloads the schema from the catalog; a prepared
  but never executed one does not (statements.md).
