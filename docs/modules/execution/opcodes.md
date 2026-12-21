# Opcodes, dispatch and the invariant validator

**Purpose.** Defines the VDBE instruction set (`Opcode`), its metadata catalog, the dispatch switch that executes it, and the validator that checks every finished program before it can run.
**Folder / namespace.** `Execution/Opcodes/VdbeOpcodes.cs` (`Opcode`, `VdbeOpFlags`), `Execution/Opcodes/OpcodeCatalog.cs` (`OpcodeCatalog`, `OpcodeMetadata`, `OpcodeFamily`, `OpcodeTraits`), `Execution/Core/VdbeExecutor.cs` (`ExecuteLoop`), `Execution/Core/VdbeInvariantValidator.cs`, `Execution/Core/VdbeBuilder.cs`. Namespace `SatsaviDB.Execution`.
**Depends on / used by.** The compiler's code generators emit opcodes through `VdbeBuilder`; the executor consumes them.

## Instruction format
`VdbeOp` (`Core/VdbeTypes.cs`): `Opcode`, `P1`, `P2`, `P3` (int), `P5` (ushort flags, for example `VdbeOpFlags.InsertUseCurrentPosition`, `InsertKeepsLastRowid` (UPDATE writes leave `last_insert_rowid()` alone), `DeleteWithoutChangeCount` (moved-row and REPLACE deletes), `NotExists*` cache flags), `P4Type` and `P4Union P4` (`I`, `I64`, `R`, `Z` string, `Blob`, `P` object spec, `Ai` int[], `PProgram`, `PKeyInfo`, `FuncCache`).
Conventions follow SQLite loosely: `P2` is usually a jump target or destination register, `P1` a cursor or source register.
`If` never jumps on NULL. `IfNot` jumps on NULL unless `P3 != 0`: WHERE/ON/HAVING code passes `P3 = 0` so UNKNOWN rejects the row; CHECK, partial-index and DDL callers pass `P3 = 1` so NULL falls through.

## Catalog
- `Opcode` is a plain `int` enum with numeric ranges per family. `OpcodeCatalog.Classify` maps value ranges to `OpcodeFamily`: `<20` ControlFlow, `<70` Register, `<90` Comparison, `<120` Cursor, `<170` RowAndIndex, `<200` TransactionAndSchema, `<230` SetAndProgram, `<280` AggregateAndFunction, `<340` Extension, else Analytical. Highest value is 385.
- Aliases exist: `Int = Integer = 20`, `NotUsed = Noop = 0`. `OpcodeCatalog.Build` uses `Enum.GetValues<Opcode>().Distinct()`.
- `OpcodeTraits.DeclaresCursor`: `OpenRead`, `OpenWrite`, `OpenDup`, `OpenAutoindex`, `OpenEphemeral`, `OpenPseudo`, `ReopenIdx`, `SorterOpen`, `OpenIndex`.
- `OpcodeTraits.Unsupported`: `FkCheck2`, `FtsInsert`, `FtsDelete`, `RTreeInsert`, `RTreeDelete`, `RTreeScan`. Programs containing them fail validation.
- `OpcodeCatalog` is static and immutable after type initialisation. It is the single source of runtime opcode metadata: dispatch stays in the executor switch, while the validator and diagnostics read the catalog.

## Dispatch
`VdbeExecutor.ExecuteLoop` is one `switch` over `op.Opcode`. Small ops are inline; others call helpers in partial-class files:

| File | Ops (examples) |
|---|---|
| `Memory/VdbeExecutor.RegisterOps.cs` | `String`, `Null`, `Blob`, `Move` |
| `Memory/VdbeExecutor.MemOps.cs` | `Copy`, `SCopy`, `Concat`, logic |
| `Memory/VdbeExecutor.Arithmetic.cs` | `Add`/`Subtract`/`Multiply`/`Divide`/`Remainder`, `Negative`, `Cast` value conversion (SQLite numeric rules, overflow to REAL; see [compiler/expressions.md](../compiler/expressions.md)) |
| `Operations/VdbeExecutor.ComparisonOps.cs`, `ValueFilterOps.cs` | comparisons, filters |
| `Operations/VdbeExecutor.ResultOps.cs`, `FastResultOps.cs` | `ResultRow*`, fused result paths |
| `Operations/VdbeExecutor.FunctionOps.cs` | `Function`, `PureFunc*`, `AggStep`, `AggFinal` |
| `Operations/VdbeExecutor.SubqueryOps.cs` | `SubQueryEval`, `VCallStmt` (triggers), ephemeral set ops |
| `Operations/VdbeExecutor.RecursionOps.cs` | `EphTakeNext` (next row of an ordered recursion, `RecursionQueue`), rows read on demand |
| `Operations/VdbeExecutor.DmlOps.cs` | `Insert`, `Delete`, patching |
| `Operations/VdbeExecutor.TransactionOps.cs`, `SchemaOps.cs`, `StorageControlOps.cs`, `StorageCounterOps.cs`, `DatabaseSettingOps.cs`, `MaintenanceOps.cs`, `CollectionOps.cs` | transactions, DDL, pragmas, integrity check, journal mode |
| `Cursors/*` | open, seek, scan, column, rowid caches (see [cursors.md](cursors.md)) |
| `Records/VdbeExecutor.RecordOps.cs` | `MakeRecord`, `PatchRecord` |
| `Aggregation/*`, `Sorting/*`, `Joins/*`, `Windows/*`, `VirtualTables/*` | see the matching docs |
| `Opcodes/VdbeExecutor.ProgramOps.cs` | `SqlExec`, `Program` (sub-programs), trigger parameters, FK counters |

Opcodes in the enum without a `case` in `ExecuteLoop` (verified by search): `FkCheck2`, `FtsDelete`, `FtsInsert`, `RTreeDelete`, `RTreeInsert`, `RTreeScan` and `GetUnmatchedOuterRow` (all marked Unsupported; the outer hash join `GetUnmatchedOuterRow` was meant for is not implemented), plus `CreateVirtualTable` (no longer emitted; `MetadataCompiler` builds virtual tables at compile time), which is **not** marked Unsupported and would hit the `default` branch ("Unimplemented opcode") at run time.
`VOpen`, `VFilter`, `VNext`, `VColumn`, `VUpdate`, `VCreate`, `VDestroy`, `VBegin`, `VCheck`, `VInitIn`, `VRename` dispatch to `ExecuteVirtualTableMarker`, which is empty.

### Opcode notes
- `IfNot` jumps on NULL as well as on false when P3 is 0 (UNKNOWN rejects the row in WHERE/ON/HAVING); callers that need NULL to fall through set P3.
- `LikePrefixColumn` writes NULL when the cursor is on a null row or the cached record header shows the field NULL or missing, else 0/1 (negated when P5 is set). Non-text values count as no match.
- `GetOrPrepareStatement` caches the prepared statement per subquery key in `ExecutionFrame.PreparedStatements` and resets it on reuse (`SatsaviStatement.ResetForNextEvaluation`), so correlated and uncorrelated subqueries are parsed and compiled once per frame. It marks the nested frame `RetainsBuildStructures`, so hash join tables that read only the inner table are built once and reused across outer rows while the data is unchanged ([joins-and-windows.md](joins-and-windows.md#retained-build-tables-correlated-subqueries)).
- `SubQueryEval` runs SQL text as a nested statement. `GetOrPrepareStatement` copies the outer program's bound parameters into it (`BindOuterParameters`, slot by slot); the serializer writes every variable as `?N` with its original number (`StatementSerializer`, `ExprKind.Variable`) and `SqlStatementCompiler.ReserveVariables` sizes `AVar` from `Statement.VariableCount`, so a parameter used only inside a subquery is still bound. Every nested step goes through `StepSubquery`: `Error` (a `Halt` with an error, a storage failure) throws `SatsaviException` with the nested message and codes instead of ending the loop as if the subquery had no more rows.

### Peephole fast paths
Several handlers inspect the *following* ops and, when they match a fixed shape, produce the row themselves and jump past them. Examples (verified): `ExecuteColumn` (next op is a one-column `ResultRow` reading the same register), `ExecuteSorterData` (next op is `ResultRow` of the same width), `TryReturnMaterializedCoveredJoinResult` (`Column`/`FastColumn`, `ResultRow2`, `Next`, `Next`), `TryReturnSimpleRowidSeekResult` (only when the reads cover every `ResultRow` register, `TryGetSimpleRowidSeekResultShape`; a value computed before the seek, as in `SELECT cid, (SELECT ...)`, came out NULL), `TryReturnIndexTableResult3`, `TryReturnRowidLookupJoinResult`. `IndexCoveredResult` advances the native index cursor in reverse when its P5 direction flag is set, so a descending covered scan needs no separate `Prev` (pinned by `QueryOptimizationTests`). About 23 sites index `opcodes[nextPc...]`. A change to the code generator's op order can silently disable these paths (results stay correct, speed drops); a change to the semantics of the matched ops must be mirrored in the fast path.

### Sub-programs and nested SQL
- `Program` (`ExecuteProgram`) builds a new `Vdbe` and `VdbeExecutor` for `P4.PProgram`, sharing `Db` and `Btree`, and steps it to completion. The nested executor's resources (cursors, `BtCursor`s) are never released explicitly.
- `SqlExec` runs `P4.Z` through `connection.CreateCommand().ExecuteNonQuery()` (with `BypassOperationLease`) and swallows all exceptions on purpose: a nested SQL failure never halts the parent program.
- `VCallStmt` runs trigger bodies via cached `SatsaviCommand`s (`ExecutionFrame.TriggerCommands`), passing NEW/OLD rows through `Schema.TriggerNewRow` / `TriggerOldRow`, which are restored to the outer trigger's rows afterwards. WHEN is evaluated once, on the first statement of the program.
- `IfTriggerIgnoredRow` jumps to `P2` when the trigger program that just ended ran `RAISE(IGNORE)`.

### Schema opcodes (`Operations/VdbeExecutor.SchemaOps.cs`)

- `CreateBtree` with a `schema.object` tag creates the b-tree in that attached
  database and records the root page on the table of that schema
  (`DatabaseSchema.FindTable(name, schema)`), never on a main table of the same
  name (`AttachedSchemaNameResolutionTests`).
- `IntegrityCk`: index entry counts and mismatches
  (`SatsaviConnection.AppendIndexIntegrityErrors`), duplicate unique keys and
  b-tree structure. Like SQLite it does not check foreign keys (that is
  `PRAGMA foreign_key_check`); it used to report them. A unique index whose loaded
  entries hold two equal keys without NULLs adds `non-unique entry in index <name>`
  (`AppendUniqueIndexErrors`, `IndexInfo.HasDuplicateKey`), as SQLite does.
- `LoadAnalysis` and `ParseSchema` are markers: statistics are loaded by the
  connection and compiler, and DDL execution updates the schema itself.
- `IncrVacuum` (`ExecuteIncrementalVacuumMarker`, `MaintenanceOps.cs`) is a
  reserved no-op. `Vacuum` takes a `VacuumOperation` in P1 and the database in P4: `CheckOnly` refuses an open
  transaction before anything is written, `Compact` repacks the database inside the statement's transaction
  (`BTree.Compact`, ADR-0032), `CopyToFile` writes a packed copy to the file in register P2 (`VacuumInto`).

## Invariant validator
`VdbeInvariantValidator.Validate(Vdbe)` runs from `VdbeBuilder.FinalizeProgram`. It throws `SatsaviException("VDBE invariant validation failure: ...")` when:
- counts are negative or `NOp > AOp.Length`;
- an opcode value is not in `OpcodeCatalog`, or is Unsupported;
- a jump target (`ValidateJumpTargets`, per-opcode list) is outside `[0, NOp]` (see `CheckTarget`);
- a register operand is outside `[1, nMem]` (register 0 is never valid) (`ValidateRegisterOperands`, `CheckReg`, `CheckRegRange`), where `nMem = max(NMem, AMem.Length - 1)`;
- a cursor operand is outside `[0, nCursor)` (`ValidateCursorOperands`), where `nCursor` is raised to cover every `DeclaresCursor` op's `P1`;
- a `Program` op has no sub-program, or sub-programs recurse (`ValidateSubProgram` checks `PNext` chains too).
Opcodes not listed in a validator switch are not operand-checked.

## Tests
`tests/SatsaviDB.Tests/Execution/VdbeOpcodeCatalogTests.cs` (every distinct enum value is catalogued, unknown values rejected, cursor/unsupported metadata), `VdbeInvariantValidatorTests.cs`, `VdbeHotPathTests.cs`.

## How to change it

To add an opcode:
1. Add the enum member in `VdbeOpcodes.cs` with a value inside the numeric range of its family (the family is derived from the value, not declared).
2. If it opens a cursor in `P1`, add it to `OpcodeCatalog.Traits` (`DeclaresCursor`). If it is a placeholder, mark it `Unsupported` there so programs using it fail at build time.
3. Add a `case` in `VdbeExecutor.ExecuteLoop`. Put non-trivial logic in a helper in the matching partial file. Jumps: set `pc = op.P2; continue;`. Returning a row: fill `_frame.EnsureResultRow(n)`, set `_v.Pc = nextPc`, return `StepResult.Row`.
4. Register its jump, register and cursor operands in `VdbeInvariantValidator` (`ValidateJumpTargets`, `ValidateRegisterOperands`, `ValidateCursorOperands`).
5. If it holds state across steps, store it on the cursor or `ExecutionFrame` and clear it in the places listed in [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md#how-to-change-it).
6. If it writes text or blobs into registers, follow the `Mem` rules in [memory-and-records.md](memory-and-records.md#how-to-change-it).
7. Emit it from the compiler through `VdbeBuilder`; add catalog/validator tests and a SQL-level test.

## Known issues and risks
- `op.P4.FuncCache` and `op.P4.Blob` are written at run time into `AOp`, which is shared by all clones of a cached plan (`Vdbe.CloneTemplate`). The values are deterministic (`FunctionRegistry.Lookup` result, UTF-8 of `P4.Z`) so concurrent writes race benignly. Unverified: whether two clones of one template ever run on different threads at once.
- `ExecuteSorterOpen` scans the whole `AOp` array on every open to detect `SorterRow` (cost O(NOp) per open).
- `BatchOperations` and `IndexSeekBuffer` had no callers and were removed.
