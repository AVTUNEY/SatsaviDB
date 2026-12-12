using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private static bool HasVirtualColumns(TableInfo table)
    {
        foreach (var column in table.Columns)
        {
            if (column.IsGenerated && !column.IsStored)
                return true;
        }

        return false;
    }

    private static void EmitGeneratedColumns(TableInfo table, int baseReg, string tableName, CompileContext ctx,
        bool virtualOnly)
    {
        var order = GeneratedColumnOrder(table);
        if (order.Count == 0)
            return;

        var rowContext = CreateRowContext(ctx, baseReg, table, tableName);
        foreach (int i in order)
        {
            var column = table.Columns[i];
            if (virtualOnly && column.IsStored)
                continue;
            ExprCompiler.Compile(column.GeneratedExpr!, baseReg + i, rowContext);
            ExprCompiler.EmitColumnStorageAffinity(ctx.Builder, table, i, baseReg + i);
        }
    }

    private static void EmitStoredRecord(TableInfo table, int baseReg, int columnCount, int recordReg,
        CompileContext ctx)
    {
        var b = ctx.Builder;
        if (!HasVirtualColumns(table))
        {
            b.AddOp3(Opcode.MakeRecord, baseReg, columnCount, recordReg);
            return;
        }

        int stored = ctx.AllocTemp(Math.Max(columnCount, 1));
        for (int i = 0; i < columnCount; i++)
        {
            var column = i < table.Columns.Count ? table.Columns[i] : null;
            if (column is { IsGenerated: true, IsStored: false })
                b.AddOp2(Opcode.Null, 0, stored + i);
            else
                b.AddOp2(Opcode.SCopy, baseReg + i, stored + i);
        }

        b.AddOp3(Opcode.MakeRecord, stored, columnCount, recordReg);
    }

    private static List<int> GeneratedColumnOrder(TableInfo table)
    {
        var order = new List<int>();
        var state = new int[table.Columns.Count];
        for (int i = 0; i < table.Columns.Count; i++)
            VisitGeneratedColumn(table, i, state, order);
        return order;
    }

    private static void VisitGeneratedColumn(TableInfo table, int index, int[] state, List<int> order)
    {
        var column = table.Columns[index];
        if (state[index] != 0 || !column.IsGenerated || column.GeneratedExpr == null)
            return;
        state[index] = 1;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectReferencedColumnNames(column.GeneratedExpr, table.Name, referenced);
        foreach (string name in referenced)
        {
            int dependency = table.ColumnIndex(name);
            if (dependency >= 0 && state[dependency] == 0)
                VisitGeneratedColumn(table, dependency, state, order);
        }

        state[index] = 2;
        order.Add(index);
    }

    private static void CollectReferencedColumnNames(Expr? expr, string tableName, ISet<string> names)
    {
        if (expr == null)
            return;
        if (expr.Kind == ExprKind.Column && expr.Name != null &&
            (expr.TableName == null || string.Equals(expr.TableName, tableName, StringComparison.OrdinalIgnoreCase)))
            names.Add(expr.Name);
        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
                CollectReferencedColumnNames(arg, tableName, names);
        }

        CollectReferencedColumnNames(expr.LeftExpr, tableName, names);
    }

    private static void AddDependentGeneratedColumns(TableInfo table, ISet<string> changed)
    {
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var column in table.Columns)
            {
                if (!column.IsGenerated || column.GeneratedExpr == null || changed.Contains(column.Name))
                    continue;
                var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectReferencedColumnNames(column.GeneratedExpr, table.Name, referenced);
                if (!referenced.Overlaps(changed))
                    continue;
                changed.Add(column.Name);
                grew = true;
            }
        }
    }
}
