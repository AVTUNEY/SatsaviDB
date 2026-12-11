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
                $"{table.Name}.{col.Name}");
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

    private static void EmitForeignKeyInsertCheckCore(
        TableInfo? table, int baseReg, int startCursor,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (table == null || table.ForeignKeys == null || table.ForeignKeys.Count == 0)
            return;

        for (int fi = 0; fi < table.ForeignKeys.Count; fi++)
        {
            var fk = table.ForeignKeys[fi];
            var parent = schema.FindTable(fk.ParentTable, "main");
            if (parent == null) continue;
            int parentRoot = parent.RootPage > 0 ? parent.RootPage : 1;
            int fkCursor = startCursor + fi;
            b.AllocCursor(fkCursor + 1);
            b.AddOp3(Opcode.OpenRead, fkCursor, parentRoot, 0);

            int fkValReg = ctx.AllocTemp();
            int skipLabel = b.MakeLabel();
            int okLabel = b.MakeLabel();

            b.AddOp2(Opcode.SCopy, baseReg + fk.LocalColIndex, fkValReg);

            b.AddOp2(Opcode.IsNull, fkValReg, skipLabel);

            b.AddOp3(Opcode.Found, fkCursor, okLabel, fkValReg);

            if (fk.InitiallyDeferred)
            {
                b.AddOp2(Opcode.FkCounter, 0, 1);
            }
            else
            {
                b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintForeignKey, 0, 0, "FOREIGN KEY constraint failed");
            }

            b.ResolveLabel(okLabel);
            b.ResolveLabel(skipLabel);
        }
    }

    private static void EmitForeignKeyDeleteCheckCore(
        string tableName, int rowidReg,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        foreach (var childTable in schema.AllTables())
        {
            if (childTable.ForeignKeys == null) continue;
            foreach (var fk in childTable.ForeignKeys)
            {
                if (!string.Equals(fk.ParentTable, tableName, StringComparison.OrdinalIgnoreCase))
                    continue;

                int childRoot = childTable.RootPage > 0 ? childTable.RootPage : 1;
                int childCursor = ctx.AllocCursorNum();
                b.AllocCursor(childCursor + 1);

                switch (fk.OnDelete)
                {
                    case FkAction.Restrict:
                    case FkAction.NoAction:
                        {
                            b.AddOp3(Opcode.OpenRead, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int notMatchL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, notMatchL, rowidReg);
                            b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintForeignKey, 0, 0, "FOREIGN KEY constraint failed");
                            b.ResolveLabel(notMatchL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.Cascade:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, skipL, rowidReg);
                            b.AddOp1(Opcode.Delete, childCursor);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.SetNull:
                    case FkAction.SetDefault:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, skipL, rowidReg);

                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int childRidReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, childRidReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.Null, 0, colBase + fk.LocalColIndex);
                            int childRecReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, childRecReg);
                            b.AddOp3(Opcode.Insert, childCursor, childRecReg, childRidReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                }
            }
        }
    }

    private static void EmitForeignKeyUpdateCheckCore(
        string tableName, int oldRowidReg, int newRowidReg,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        foreach (var childTable in schema.AllTables())
        {
            if (childTable.ForeignKeys == null) continue;
            foreach (var fk in childTable.ForeignKeys)
            {
                if (!string.Equals(fk.ParentTable, tableName, StringComparison.OrdinalIgnoreCase))
                    continue;

                int childRoot = childTable.RootPage > 0 ? childTable.RootPage : 1;
                int childCursor = ctx.AllocCursorNum();
                b.AllocCursor(childCursor + 1);

                switch (fk.OnUpdate)
                {
                    case FkAction.Restrict:
                    case FkAction.NoAction:
                        {
                            b.AddOp3(Opcode.OpenRead, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintForeignKey, 0, 0, "FOREIGN KEY constraint failed");
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.Cascade:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int ridReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, ridReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.SCopy, newRowidReg, colBase + fk.LocalColIndex);
                            int recReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, recReg);
                            b.AddOp3(Opcode.Insert, childCursor, recReg, ridReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.SetNull:
                    case FkAction.SetDefault:
                        {
                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int ridReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, ridReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.Null, 0, colBase + fk.LocalColIndex);
                            int recReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, recReg);
                            b.AddOp3(Opcode.Insert, childCursor, recReg, ridReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }
                }
            }
        }
    }
}
