using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class SqlStatementCompiler
{
    private static void ApplyResultColumnNames(List<string?>? names, VdbeBuilder b)
    {
        if (names == null || names.Count != b.Vdbe.NResColumn)
            return;
        for (int i = 0; i < names.Count; i++)
        {
            if (names[i] != null)
                b.SetColName(i, 0, names[i]!);
        }
    }

    public static SatsaviStatement Compile(
        Statement stmt,
        DatabaseSchema schema,
        StringInterningPool? pool = null,
        bool caseSensitiveLike = false,
        bool reportNameErrors = true)
    {
        if (stmt.HasCtes)
            SchemaQualifier.PrepareCommonTables(stmt, schema);
        SchemaQualifier.ResolveSearchOrder(stmt, schema);
        if (stmt is not CreateTableStmt { IfNotExists: true } create || schema.FindTable(create.Table, create.Schema ?? "main") == null)
            NameResolver.Resolve(stmt, schema, reportNameErrors);
        var vdbe = new VdbeType { ZSql = stmt.GetType().Name };
        var b = new VdbeBuilder(vdbe);

        switch (stmt)
        {
            case Select sel:
                List<string?>? names = DerivedTableColumns.OutputNameOverrides(sel, schema);
                PhysicalPlanCompiler.Compile(LimitedAggregate.Separate(sel), b, schema, pool, caseSensitiveLike);
                ApplyResultColumnNames(names, b);
                break;
            case InsertStmt ins:
                b.AllocCursor(DmlCompiler.TargetCursorCount);
                DmlCompiler.Compile(ins, b, schema);
                b.Vdbe.CountedRowChanges = RowChangeCounting.Inserts;
                break;
            case UpdateStmt upd:
                b.AllocCursor(DmlCompiler.TargetCursorCount);
                DmlCompiler.Compile(upd, b, schema);
                b.Vdbe.CountedRowChanges = RowChangeCounting.Inserts;
                break;
            case DeleteStmt del:
                b.AllocCursor(DmlCompiler.TargetCursorCount);
                DmlCompiler.Compile(del, b, schema);
                b.Vdbe.CountedRowChanges = RowChangeCounting.Deletes;
                break;
            case CreateTableStmt ct:
                DdlCompiler.Compile(ct, b, schema);
                break;
            case DropTableStmt dt:
                DdlCompiler.Compile(dt, b, schema);
                break;
            case CreateIndexStmt ci:
                DdlCompiler.Compile(ci, b, schema);
                break;
            case DropIndexStmt di:
                DdlCompiler.Compile(di, b, schema);
                break;
            case BeginStmt beg:
                TclCompiler.Compile(beg, b);
                break;
            case CommitStmt cs:
                TclCompiler.Compile(cs, b);
                break;
            case RollbackStmt rb:
                TclCompiler.Compile(rb, b);
                break;
            case SavepointStmt sp:
                TclCompiler.Compile(sp, b);
                break;
            case ReleaseStmt rel:
                TclCompiler.Compile(rel, b);
                break;
            case PragmaStmt pr:
                PragmaCompiler.Compile(pr, b, schema);
                break;
            case ExplainStmt ex:
                return PhysicalSelectCompiler.CompileExplain(ex, schema, pool, caseSensitiveLike);
            case AlterTableStmt alt:
                DdlCompiler.Compile(alt, b, schema);
                break;
            case CreateTriggerStmt ct2:
                TriggerCompiler.Compile(ct2, b, schema);
                break;
            case DropTriggerStmt dt2:
                TriggerCompiler.Compile(dt2, b, schema);
                break;
            case AttachStmt att:
                CompileAttach(att, b, schema);
                break;
            case DetachStmt det:
                b.AddOp4Str(Opcode.DetachDb, 0, 0, 0, det.SchemaName ?? "");
                b.AddOp0(Opcode.Halt);
                break;
            case VacuumStmt { IntoFile: { } target } vacuum:
                CompileVacuumInto(vacuum.Schema, target, b, schema);
                break;
            case VacuumStmt plainVacuum:
                MetadataCompiler.CompileVacuum(plainVacuum.Schema ?? "main", b, schema);
                break;
            case AnalyzeStmt ana:
                MetadataCompiler.Compile(ana, b, schema);
                break;
            case ReindexStmt rei:
                MetadataCompiler.Compile(rei, b, schema);
                break;
            case CreateVirtualTableStmt cvt:
                MetadataCompiler.Compile(cvt, b, schema);
                break;
            default:
                b.AddOp0(Opcode.Halt);
                break;
        }

        vdbe.ChangesSchema = stmt is CreateTableStmt or DropTableStmt or CreateIndexStmt or DropIndexStmt or
            AlterTableStmt or CreateTriggerStmt or DropTriggerStmt or CreateVirtualTableStmt or
            ReindexStmt or VacuumStmt { IntoFile: null };
        ReserveVariables(vdbe, stmt.VariableCount);
        b.FinalizeProgram();
        return new SatsaviStatement(vdbe);
    }

    private static void ReserveVariables(VdbeType vdbe, int count)
    {
        if (count <= vdbe.NVar)
            return;
        vdbe.NVar = count;
        if (vdbe.AVar.Length >= count)
            return;
        var variables = new Mem[count];
        vdbe.AVar.CopyTo(variables, 0);
        for (int i = vdbe.AVar.Length; i < variables.Length; i++)
            variables[i] = new Mem();
        vdbe.AVar = variables;
    }

    private static void CompileAttach(AttachStmt att, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp4Str(Opcode.AttachDb, 0, EmitFileName(att.FileName, b, schema), 0, att.SchemaName ?? "aux");
        b.AddOp0(Opcode.Halt);
    }

    private static void CompileVacuumInto(string? schemaName, Expr target, VdbeBuilder b, DatabaseSchema schema)
    {
        if (schemaName != null && !schema.HasSchema(schemaName))
            throw new SatsaviException($"unknown database {schemaName}");
        b.AddOp4Str(Opcode.Vacuum, VacuumOperation.CopyToFile, EmitFileName(target, b, schema), 0, schemaName ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static int EmitFileName(Expr file, VdbeBuilder b, DatabaseSchema schema)
    {
        Expr name = file is { Kind: ExprKind.Column, TableName: null, Name: { } identifier }
            ? new Expr { Kind = ExprKind.Lit_String, StrVal = identifier }
            : file;
        var context = new CompileContext { Builder = b, Schema = schema };
        int register = context.AllocTemp();
        ExprCompiler.Compile(name, register, context);
        return register;
    }
}
