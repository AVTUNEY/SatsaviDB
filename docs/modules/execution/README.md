# Execution (VDBE)

**Purpose.** Runs compiled bytecode programs (`Vdbe`) produced by the compiler. One `VdbeExecutor` interprets one program at a time: it owns the register file view, opens B-tree / ephemeral / sorter / virtual cursors, produces result rows, and halts with a result code. `SatsaviStatement` is the internal statement handle that wraps a `Vdbe` plus its executor and is pooled across commands.

**Folder / namespace.** `src/SatsaviDB/Execution/**`, namespace `SatsaviDB.Execution`. The pool for statements lives in `src/SatsaviDB/Infrastructure/Memory/StatementPool.cs` (namespace `SatsaviDB.Infrastructure.Memory`).

**Depends on / used by.**
- Depends on: Storage (`BTree`, `BtCursor`, `BtCursorPool`, `PersistentIndexStore`), Functions (`FunctionRegistry`, `SatsaviContext`, `SatsaviAggContext`, `BuiltinFunctions.Copy`), Infrastructure memory pools (`MemArrayPool`, `EphemeralSetPool`, `RowSetPool`, `Utf8BufferPool`, `ObjectPool<T>`), `SatsaviConnection` (schema, `ExecutionMemory`, attached databases), `Pager.ContentVersion` (cursor cache validity).
- Used by: the compiler (`VdbeBuilder` builds `Vdbe`; `SqlStatementCompiler` constructs `SatsaviStatement`), `SatsaviConnection.Prepare` / `RentCachedStatement`, `SatsaviCommand`, `SatsaviDataReader`.

## Sub-documents

| Doc | Covers |
|---|---|
| [opcodes.md](opcodes.md) | `Opcode` enum, `OpcodeCatalog`, dispatch switch, peephole fast paths, `VdbeInvariantValidator`, how to add an opcode |
| [memory-and-records.md](memory-and-records.md) | `Mem` struct, `MemFlags` ownership bits, copy semantics, record codec, UTF-8 and string caches |
| [cursors.md](cursors.md) | `VdbeCursor`, open/seek/scan ops, row and rowid caches, ephemeral cursors |
| [aggregation.md](aggregation.md) | `AggStep`/`AggFinal`, `GroupAgg*`, `TableAgg`, rowid-join aggregates, aggregate pools |
| [sorting.md](sorting.md) | `SorterState`, top-K heap, spill to temp files |
| [joins-and-windows.md](joins-and-windows.md) | Hash join table, join fast paths, moving-sum and lag/lead window ops |
| [virtual-tables.md](virtual-tables.md) | json_each/json_tree, table functions, FTS5 / R-tree / fts5vocab cursors |
| [statement-atomicity.md](statement-atomicity.md) | Statement scope, statement savepoints, rollback of a failed statement |
| [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md) | Prepare, rent, step, reset, return; exactly what state survives pooling; process-wide state |

## Execution model

### Program
- `Vdbe` (`Core/VdbeTypes.cs`) holds `AOp` (array of `VdbeOp`: `Opcode`, `P1`..`P3`, `P4` union, `P5`), `NOp`, register arrays `AMem` (registers) and `AVar` (bound parameters, 1-based in the API, 0-based slots), cursor array `ApCsr`, `AColName`, `PResultRow`, `Pc`, `Rc`, `ZErrMsg`, `EVdbeState`, `Db` (the `SatsaviConnection`, typed `object?`) and `Btree`.
- `VdbeBuilder` (`Core/VdbeBuilder.cs`) emits ops, allocates registers (`AllocReg`, register 0 is unused) and cursors (`AllocCursor`), fixes up labels and calls `VdbeInvariantValidator.Validate` in `FinalizeProgram`, which sets `EVdbeState = Ready`.

### States
`VdbeState` is `Init`, `Ready`, `Run`, `Halt`.
- `VdbeExecutor.Step` (`Core/VdbeExecutor.Lifecycle.cs`): if `Halt`, returns `(StepResult)_v.Rc` immediately. If `Init`, sets `Pc = 0`, `Run`, calls `ReleaseExecutionState` and `ExecutionFrame.BeginExecution` and optionally prints the program listing (`SatsaviConnection.VdbeListing`). `Ready` falls straight into the loop.
- `ExecutionFrame.ResetProgram` (used by `SatsaviStatement.Reset`) sets `Pc = 0`, `Rc = 0`, `NChange = 0`, `EVdbeState = Init`, `ZErrMsg = null`.

### Interpreter loop
`VdbeExecutor.ExecuteLoop` (`Core/VdbeExecutor.cs`) reads `Pc` from the program, then runs a single `switch (op.Opcode)` over `ref VdbeOp op = ref aOp[pc]`. Jumps set `pc` and `continue`; the default path is `pc = nextPc`. Most cases delegate to `Execute*` / `ShouldJump*` helpers in the partial-class files listed in [opcodes.md](opcodes.md). Per-op trace goes to stderr when `SatsaviConnection.VdbeTrace` is set.

### Registers and cursors
- Registers are `Mem` structs mutated in place by `ref` (see [memory-and-records.md](memory-and-records.md)).
- `ExecutionFrame` (`Core/ExecutionFrame.cs`) is the executor's per-statement scratch state: function-argument buffers by arity, hash tables, per-execution scalar subquery cache, nested prepared statements, trigger commands, `OnceFlags`, search-key buffer, `Utf8Cache`.
- `EnsureCursor` grows `ApCsr` on demand (`Array.Resize`, new `VdbeCursor` objects).

### Result rows
- `ResultRow` / `ResultRow2` / `ResultRow3` (`Operations/VdbeExecutor.ResultOps.cs`) shallow-copy registers into `PResultRow` (obtained from `ExecutionFrame.EnsureResultRow`, rented from `MemArrayPool`), store `Pc = nextPc` and return `StepResult.Row`.
- Shallow copy means text/blob values in `PResultRow` alias register, cursor or cache buffers (flag `Ephem` or `Static`). They are valid only until the next `Step` on this statement. Several fast paths write straight into `PResultRow[0]` (for example `ExecuteColumn` when the next op is a one-column `ResultRow`).
- `SatsaviStatement.Column*` read `PResultRow`. `ColumnUtf8Span` returns a span into the aliased buffer (zero copy).

### Halting and errors
- `Opcode.Halt`: on `P1 == 0` commits unless `NoAutoCommit`, the connection is in an explicit transaction, or the statement joined an already open write transaction; commit failure rolls back and returns `StepResult.Error` with `ZErrMsg = "commit failed: ..."`. On `P1 != 0` it returns `Error` with `Rc = P1` and `ZErrMsg` from `P4.Z`; `Step` then undoes the statement (see [statement-atomicity.md](statement-atomicity.md)). Deferred foreign-key halts increment `DeferredFkViolations` and continue.
- Falling off the end of the program sets `Halt`, `Rc = 0`, returns `Done`.
- Unknown opcode in the switch: `ZErrMsg = "Unimplemented opcode: X"`, `Halt`, `Rc = 1`, `Error`.
- Exceptions (`SatsaviException` and others) propagate out of `Step` after the statement is undone (`AbortStatementScopeAfterException`). A `ResultCode.NoMem` exception forces `EVdbeState = Halt`, so the `finally` releases temporary operators (aggregates, hash tables, group-agg states) and their budget before the connection's next operation. Any other non-critical exception releases the same state and resets the program (`ExecutionFrame.ResetProgram`, state `Init`), so the next `Step` starts a fresh execution, as SQLite auto-resets a statement stepped after an error.
- `VdbeExecutor.Step` (`Init` branch) and `VdbeExecutor.ResetExecution` (from `SatsaviStatement.Reset`) both call `ReleaseExecutionState`: aggregate contexts and `_aggSlotIndex`, hash-join tables, group-agg states and rowid-join group results never survive into the next execution. The one exception is a nested subquery statement's retained hash build table, kept across outer rows while the inner table's `Pager.ContentVersion` is unchanged and released with the parent statement ([joins-and-windows.md](joins-and-windows.md#retained-build-tables-correlated-subqueries)).
- `StepResult` values: `Row = 100`, `Done = 101`, `Error = 1`, `Busy = 5`, `Misuse = 21`. Public error codes come from `SatsaviStatement.ErrorCode` (`Rc & 0xFF`) and `ExtendedErrorCode` (`Rc`).

## Statement lifecycle (summary)

1. Prepare: `SatsaviConnection.Prepare` either compiles (`CompileStatement` returns `new SatsaviStatement(vdbe)` from the compiler) or, for cacheable SQL, clones a cached template (`Vdbe.CloneTemplate`) and calls `RentCachedStatement`, which sets `Btree`, `Db`, `Pc`, `Rc`, `NChange`, `EVdbeState = Init`, `ZErrMsg` and calls `StatementPool.Rent`.
2. Bind: `SatsaviCommand.BindParameters` calls `BindInt64` / `BindText` / ... on `AVar`.
3. Step: `SatsaviDataReader.Read` or `SatsaviCommand.ExecuteNonQuery/ExecuteScalar` call `Step` until `Done` or `Error`.
4. Reset: `SatsaviStatement.Reset` ends an implicit read transaction and calls `ExecutionFrame.ResetProgram`. It leaves `SatsaviConnection.Changes` alone.

Row-change counters follow SQLite's `sqlite3_changes`/`sqlite3_total_changes`. `SqlStatementCompiler.Compile` sets
`Vdbe.CountedRowChanges` for INSERT and UPDATE (`Inserts`) and DELETE (`Deletes`); every other program counts nothing.
`VdbeExecutor.NoteRowInserted`/`NoteRowDeleted` add one to `Vdbe.NChange` only for that kind of write on cursor 0 (the
DML target), so index entries, catalog rows, `satsavi_sequence`, ephemeral rows and REPLACE deletes are not counted;
`PatchRecord` in place counts as the update's insert. `VdbeExecutor.PublishRowChanges` sets `Changes` and adds to
`TotalChanges` when the program halts: `NChange` on success or OR FAIL, 0 when the statement was rolled back.
`last_insert_rowid` moves only on an Insert with `VdbeOpFlags.InsertSetsLastRowid` (the INSERT row write in
`DmlCompiler.InsertRow`, not the upsert update). Triggers and FK actions run as nested statements that publish their
own counts into `TotalChanges`. A trigger program (all body statements of one firing, `VdbeOpFlags.TriggerStatement`
with `TriggerProgramStart`/`TriggerProgramEnd` on its first and last `VCallStmt`) saves `Changes` and
`LastInsertRowid` when it starts and restores them when it ends or fails (`BeginTriggerProgram`,
`EndTriggerProgram`), like SQLite's frame restore, so later body statements see the rowids of earlier ones. FK
actions (no trigger flag) restore both around each statement. `SatsaviCommand.ExecuteNonQuery` returns `NChange` (0
for DDL, TCL and PRAGMA). The table row is written before its index entries, so `NoteRowInserted` keeps the previous
`last_insert_rowid` and `UniqueConstraintFailure` puts it back when that row then fails a UNIQUE index (SQLite checks
constraints before the write). Tests: `Sql/ChangeCounterDifferentialTests.cs`, `Sql/TriggerProgramDifferentialTests.cs`.

Trigger recursion (`SatsaviConnection.TriggerPrograms.cs`): the connection owns a stack of running trigger programs
(`schema.name`), empty whenever no trigger runs. With `PRAGMA recursive_triggers` off (the default, as in SQLite) a
trigger already on the stack is skipped; otherwise a program at depth `SatsaviLimits.MaxTriggerDepth` (1000), or one
that `RuntimeHelpers.TryEnsureSufficientExecutionStack` rejects, fails with "too many levels of trigger recursion".
A nested statement failure is captured and rethrown after its `catch` block ends (`ExceptionDispatchInfo`): a
rethrow inside a catch funclet keeps every deeper frame on the stack, and a 600-level recursion overflowed it.
5. Return: `SatsaviCommand.ReleaseCompiled` calls `StatementPool.Return`, which calls `PrepareForPoolStorage` and stores the statement in the `[ThreadStatic]` slot or the shared stack.

Full detail, including the field-by-field survival list, is in [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md).

## Tests
`tests/SatsaviDB.Tests/Execution/*` (for example `StatementPoolTests`, `ExecutionFrameTests`, `VdbeHotPathTests`, `VdbeInvariantValidatorTests`, `VdbeOpcodeCatalogTests`, `MemStructTests`, `SorterAndWindowTests`, `HashJoinTests`, `EphemeralCursorStoreTests`), plus `tests/SatsaviDB.Tests/Performance/*` allocation and regression tests and the SQL-level suites in `tests/SatsaviDB.Tests/Sql/*`.

## Known issues and risks (headline)
See each sub-doc. The most serious:
- Fixed: cross-connection value corruption through Mems whose ownership flags were overwritten while `Z` was kept (see [memory-and-records.md](memory-and-records.md#known-issues-and-risks)). Only `Dyn` buffers are writable and every type change releases.
- Fixed: `BindText` wrote into a caller-owned `byte[]` previously bound with `BindBlob` (see [memory-and-records.md](memory-and-records.md#known-issues-and-risks)).
- Fixed: scalar and IN subquery results were reused across re-executions of the same prepared command (see [statement-lifecycle-and-pooling.md](statement-lifecycle-and-pooling.md#known-issues-and-risks)).
