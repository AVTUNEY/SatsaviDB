using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private const int InsertTableCursor = 0;
    private const int InsertIndexCursorBase = 100;
    private const int InsertSourceCursor = 90;
    private const int ExplicitRowidTarget = -1;

    private static void CompileInsert(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
    {
        var table = schema.FindTable(ins.Table, ins.Schema ?? "main")
            ?? throw new SatsaviException($"no such table: {QualifiedTableName(ins.Schema, ins.Table)}");

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (table.IsView)
        {
            if (!schema.HasTriggerForTable(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf))
                throw new SatsaviException($"cannot modify {ins.Table} because it is a view");
            CompileInsertIntoView(ins, table, b, schema);
            return;
        }

        var targets = ins.DefaultValues ? new List<int>() : ResolveInsertTargets(ins, table);
        string? selectSql = ins.SelectSource != null
            ? StatementSerializer.SelectWithCtesToSql(ins.Ctes, ins.SelectSource)
            : null;
        CheckInsertValueCount(ins, table, targets, selectSql, schema);
        if ((table.IsFts5 || table.IsRTree) && ins.Values is { Count: > 0 } && ins.Values[0].Count < targets.Count)
            targets.RemoveRange(ins.Values[0].Count, targets.Count - ins.Values[0].Count);

        var insert = new InsertCompilation(ins, table, targets, b, schema);
        insert.OpenCursors();

        if (ins.DefaultValues)
        {
            insert.EmitRow(static (_, _) => { });
        }
        else if (ins.Values != null)
        {
            foreach (var row in ins.Values)
            {
                insert.EmitRow((target, register) =>
                    ExprCompiler.Compile(row[target], register, insert.Context));
            }
        }
        else if (selectSql != null)
        {
            b.AllocCursor(InsertSourceCursor + 1);
            b.AddOp2(Opcode.OpenEphemeral, InsertSourceCursor, targets.Count);
            b.AddOp4Str(Opcode.SubQueryEval, InsertSourceCursor, 0, 0, selectSql);
            int endLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, InsertSourceCursor, endLabel);
            int loopTop = b.Vdbe.NOp;
            insert.EmitRow((target, register) =>
                b.AddOp3(Opcode.Column, InsertSourceCursor, target, register));
            b.AddOp2(Opcode.Next, InsertSourceCursor, loopTop);
            b.ResolveLabel(endLabel);
        }

        b.Vdbe.SkipsStatementJournal = CanSkipInsertStatementJournal(ins, table, insert.Indexes, schema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(ins.Returning?.Count ?? 0);
    }

    private static void CompileInsertIntoView(InsertStmt ins, TableInfo table, VdbeBuilder b, DatabaseSchema schema)
    {
        var ctx = new CompileContext { Builder = b, Schema = schema };
        int nViewCols = table.Columns.Count > 0 ? table.Columns.Count
            : (ins.Columns?.Count > 0 ? ins.Columns.Count : ins.Values?.FirstOrDefault()?.Count ?? 0);
        if (ins.Values != null)
        {
            foreach (var row in ins.Values)
            {
                int newReg = ctx.AllocTemp(Math.Max(nViewCols, row.Count));
                for (int ci = 0; ci < row.Count; ci++)
                    ExprCompiler.Compile(row[ci], newReg + ci, ctx);
                TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf, schema, b,
                    newRowBase: newReg, nCols: Math.Max(nViewCols, row.Count));
            }
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static string QualifiedTableName(string? schemaName, string tableName)
        => schemaName == null ? tableName : $"{schemaName}.{tableName}";

    private static List<int> ResolveInsertTargets(InsertStmt ins, TableInfo table)
    {
        var targets = new List<int>();
        if (ins.Columns == null)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (!table.Columns[i].IsGenerated)
                    targets.Add(i);
            }
            return targets;
        }

        foreach (string name in ins.Columns)
        {
            int index = table.ColumnIndex(name);
            if (index >= 0)
            {
                if (table.Columns[index].IsGenerated)
                    throw new SatsaviException($"cannot INSERT into generated column \"{name}\"");
                targets.Add(index);
            }
            else if (!table.WithoutRowid && IsRowidName(name))
            {
                targets.Add(ExplicitRowidTarget);
            }
            else
            {
                throw new SatsaviException($"table {ins.Table} has no column named {name}");
            }
        }

        return targets;
    }

    private static bool IsRowidName(string name)
        => string.Equals(name, "rowid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "_rowid_", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "oid", StringComparison.OrdinalIgnoreCase);

    private static void CheckInsertValueCount(InsertStmt ins, TableInfo table, List<int> targets, string? selectSql, DatabaseSchema schema)
    {
        int supplied;
        if (ins.Values is { Count: > 0 })
        {
            supplied = ins.Values[0].Count;
            foreach (var row in ins.Values)
            {
                if (row.Count != supplied)
                    throw new SatsaviException("all VALUES must have the same number of terms");
            }
        }
        else if (selectSql != null)
        {
            supplied = SelectResultColumnCount(selectSql, schema);
        }
        else
        {
            return;
        }

        if (supplied == targets.Count || table.IsFts5 || table.IsRTree)
            return;
        throw new SatsaviException(ins.Columns == null
            ? $"table {ins.Table} has {targets.Count} columns but {supplied} values were supplied"
            : $"{supplied} values for {targets.Count} columns");
    }

    private static int SelectResultColumnCount(string selectSql, DatabaseSchema schema)
    {
        var select = new Parser(selectSql).ParseOne();
        using var probe = SqlStatementCompiler.Compile(select, schema);
        return probe.InternalVdbe.NResColumn;
    }

    private static void EmitForeignKeyInsertCheck(TableInfo? table, int baseReg, int nextCursor, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (schema.ForeignKeysEnabled)
            EmitForeignKeyInsertCheckCore(table, baseReg, nextCursor, ctx, b, schema);
    }

    private static bool CanSkipInsertStatementJournal(
        InsertStmt ins, TableInfo table, IReadOnlyList<IndexInfo> indexes, DatabaseSchema schema)
    {
        if (table.IsFts5 || table.IsRTree)
            return false;
        bool singleRow = ins.DefaultValues || ins.Values is { Count: 1 };
        if (!singleRow || ins.SelectSource != null || ins.Returning is { Count: > 0 } ||
            ins.OnConflict == ConflictClause.Replace || ins.UpsertSetClauses is { Count: > 0 } ||
            schema.HasTriggerForTable(ins.Table, TriggerEvent.Insert))
            return false;
        foreach (var index in indexes)
        {
            if (index.Unique)
                return false;
        }

        return true;
    }

    private static bool IsIntegerPrimaryKey(ColumnInfo col)
        => PhysicalSelectCompiler.IsIntegerPrimaryKey(col);

    private static int RowidAliasColumn(TableInfo table)
    {
        if (table.WithoutRowid)
            return -1;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PrimaryKey)
                return IsIntegerPrimaryKey(table.Columns[i]) ? i : -1;
        }

        return -1;
    }
}
