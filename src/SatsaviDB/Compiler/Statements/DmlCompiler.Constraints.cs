using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private static void EmitStrictTypeChecks(TableInfo table, int baseReg, VdbeBuilder b)
    {
        for (int ci = 0; ci < table.Columns.Count; ci++)
        {
            var col = table.Columns[ci];
            if (col.IsGenerated) continue;
            string typeName = (col.TypeName ?? "ANY").ToUpperInvariant().Trim();

            int paren = typeName.IndexOf('(');
            if (paren >= 0) typeName = typeName[..paren].Trim();
            int typeCode = typeName switch
            {
                "INTEGER" or "INT" => 1,
                "REAL" => 2,
                "TEXT" => 3,
                "BLOB" => 4,
                "ANY" => 5,
                _ => 0
            };
            if (typeCode == 5 || typeCode == 0) continue;

            b.AddOp4Str(Opcode.TypeCheck, baseReg + ci, typeCode, 0,
                $"{typeName} column {table.Name}.{col.Name}");
        }
    }

    private static ConflictClause EffectiveConflict(ConflictClause statement, ConflictClause declared)
        => statement != ConflictClause.None ? statement : declared;

    private static bool ReplacesOnConflict(ConflictClause statement, TableInfo table, IEnumerable<IndexInfo> indexes)
    {
        if (statement != ConflictClause.None)
            return statement == ConflictClause.Replace;
        if (table.RowidConflict == ConflictClause.Replace)
            return true;
        foreach (var index in indexes)
        {
            if (index.Unique && index.Conflict == ConflictClause.Replace)
                return true;
        }
        return false;
    }

    private static bool DeclaresConflicts(TableInfo table, IEnumerable<IndexInfo> indexes)
    {
        if (table.RowidConflict != ConflictClause.None)
            return true;
        foreach (var index in indexes)
        {
            if (index.Unique && index.Conflict != ConflictClause.None)
                return true;
        }
        return false;
    }

    private static bool ChecksRowidAfterIndexes(ConflictClause statement, TableInfo table)
        => table.RowidConflict == ConflictClause.Replace && (statement == ConflictClause.None || table.WithoutRowid);

    private static int[] ConstraintCheckOrder(IReadOnlyList<IndexInfo> indexes)
    {
        var order = new int[indexes.Count];
        int next = 0;
        foreach (bool declaredReplace in DeclaredReplaceLast)
        {
            for (int i = indexes.Count - 1; i >= 0; i--)
            {
                if (indexes[i].Conflict == ConflictClause.Replace == declaredReplace)
                    order[next++] = i;
            }
        }
        return order;
    }

    private static readonly bool[] DeclaredReplaceLast = [false, true];

    private static int HaltAction(ConflictClause conflict) => conflict switch
    {
        ConflictClause.Fail => ConstraintAction.Fail,
        ConflictClause.Rollback => ConstraintAction.Rollback,
        _ => ConstraintAction.Abort,
    };

    private static void EmitNotNullDefaults(TableInfo table, int rowBase, ConflictClause mode, CompileContext rowContext, VdbeBuilder b)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            if (!column.NotNull || column.IsGenerated || column.DefaultExpr == null ||
                EffectiveConflict(mode, column.NotNullConflict) != ConflictClause.Replace)
                continue;
            int present = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, rowBase + i, present);
            ExprCompiler.Compile(column.DefaultExpr, rowBase + i, rowContext);
            b.ResolveLabel(present);
        }
    }

    private static void EmitCheckConstraints(
        TableInfo? table, int baseReg, string tableName,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema,
        ConflictClause mode, int skipLabel)
    {
        if (table == null) return;

        for (int ci = 0; ci < table.Columns.Count; ci++)
        {
            var col = table.Columns[ci];
            if (!col.NotNull) continue;
            int okLabel = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, baseReg + ci, okLabel);
            ConflictClause conflict = EffectiveConflict(mode, col.NotNullConflict);
            if (conflict == ConflictClause.Ignore)
                b.AddOp2(Opcode.Goto, 0, skipLabel);
            else
                b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintNotNull, HaltAction(conflict), 0,
                    $"NOT NULL constraint failed: {table.Name}.{col.Name}");
            b.ResolveLabel(okLabel);
        }

        if (table.CheckExprs == null || table.CheckExprs.Count == 0) return;

        var checkCtx = new CompileContext
        {
            Builder = b,
            Schema = schema,
            RowBaseReg = baseReg,
            RowTable = table,
            RowTableName = tableName
        };
        checkCtx.Tables.Add((tableName, table, 0));

        for (int checkIndex = 0; checkIndex < table.CheckExprs.Count; checkIndex++)
        {
            var checkExpr = table.CheckExprs[checkIndex];
            int condReg = checkCtx.AllocTemp();
            int okLabel = b.MakeLabel();

            ExprCompiler.Compile(checkExpr, condReg, checkCtx);

            b.AddOp2(Opcode.IsNull, condReg, okLabel);
            b.AddOp2(Opcode.If, condReg, okLabel);
            string cname = (checkIndex < table.CheckNames.Count ? table.CheckNames[checkIndex] : null) ?? tableName;
            if (mode == ConflictClause.Ignore)
                b.AddOp2(Opcode.Goto, 0, skipLabel);
            else
                b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintCheck, HaltAction(mode), 0, $"CHECK constraint failed: {cname}");
            b.ResolveLabel(okLabel);
        }
    }
}
