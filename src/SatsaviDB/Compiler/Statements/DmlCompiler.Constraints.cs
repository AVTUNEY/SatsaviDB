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

    private static void EmitCheckConstraints(
        TableInfo? table, int baseReg, string tableName,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema,
        int action = ConstraintAction.Abort, int? ignoreLabel = null)
    {
        if (table == null) return;

        for (int ci = 0; ci < table.Columns.Count; ci++)
        {
            var col = table.Columns[ci];
            if (!col.NotNull || col.IsGenerated) continue;
            int okLabel = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, baseReg + ci, okLabel);
            if (ignoreLabel is int skipNotNull)
                b.AddOp2(Opcode.Goto, 0, skipNotNull);
            else
                b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintNotNull, action, 0,
                    $"NOT NULL constraint failed: {tableName}.{col.Name}");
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
            if (ignoreLabel is int skipCheck)
                b.AddOp2(Opcode.Goto, 0, skipCheck);
            else
                b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintCheck, action, 0, $"CHECK constraint failed: {cname}");
            b.ResolveLabel(okLabel);
        }
    }
}
