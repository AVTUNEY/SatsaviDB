using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    internal const int TargetCursorCount = 1;
    private const int InsertTableCursor = 0;
    private const int InsertIndexCursorBase = 100;
    private const int InsertSourceCursor = 90;
    private const int InsertSequenceCursor = 95;
    private const int ExplicitRowidTarget = -1;
    private const int IgnoredTarget = -2;

    private static void CompileInsert(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
    {
        var table = schema.FindTable(ins.Table, ins.Schema ?? "main")
            ?? throw new SatsaviException($"no such table: {QualifiedTableName(ins.Schema, ins.Table)}");
        EnsureTableMayBeModified(table, schema);
        ins.Returning = ExpandReturning(ins.Returning, table);

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (table.IsView)
        {
            if (!schema.HasTriggerForTable(table, TriggerEvent.Insert, TriggerTiming.InsteadOf))
                throw new SatsaviException($"cannot modify {ins.Table} because it is a view");
            CompileInsertIntoView(ins, table, b, schema);
            return;
        }

        var targets = ins.DefaultValues ? new List<int>() : ResolveInsertTargets(ins, table);
        string? selectSql = ins.SelectSource != null
            ? StatementSerializer.SelectWithCtesToSql(ins.Ctes, ins.SelectSource)
            : null;
        CheckInsertValueCount(ins, targets, selectSql, schema);

        CheckUpsertTargets(ins, table, schema);
        var insert = new InsertCompilation(ins, table, targets, b, schema);
        insert.OpenCursors();
        ReturnedRows.EmitOpen(ins.Returning, b);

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
            EmitInsertSelectLoop(selectSql, targets.Count, b, insert.EmitRow);
        }

        insert.EmitSequenceStore();
        ReturnedRows.EmitReturn(ins.Returning, b);
        b.Vdbe.SkipsStatementJournal = CanSkipInsertStatementJournal(ins, table, insert.Indexes, schema);
        b.AddOp0(Opcode.Halt);
        SetReturningColumnNames(b, ins.Returning, table);
    }

    private static void EmitInsertSelectLoop(
        string selectSql, int columnCount, VdbeBuilder b, Action<Action<int, int>> emitRow)
    {
        b.AllocCursor(InsertSourceCursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, InsertSourceCursor, columnCount);
        b.AddOp4Str(Opcode.SubQueryEval, InsertSourceCursor, 0, 0, selectSql);
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, InsertSourceCursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        emitRow((position, register) => b.AddOp3(Opcode.Column, InsertSourceCursor, position, register));
        b.AddOp2(Opcode.Next, InsertSourceCursor, loopTop);
        b.ResolveLabel(endLabel);
    }

    private static void EmitReturnedViewRow(List<ResultColumn>? returning, TableInfo view, int rowBase, CompileContext ctx)
    {
        if (returning is not { Count: > 0 })
            return;
        int rowidReg = ctx.AllocTemp();
        ctx.Builder.AddOp2(Opcode.Null, 0, rowidReg);
        EmitReturningFromRegs(returning, rowBase, view.Columns.Count, rowidReg, view, ctx, ctx.Builder);
    }

    private static void CompileInsertIntoView(InsertStmt ins, TableInfo view, VdbeBuilder b, DatabaseSchema schema)
    {
        var targets = ins.DefaultValues ? new List<int>() : ResolveInsertTargets(ins, view);
        string? selectSql = ins.SelectSource != null
            ? StatementSerializer.SelectWithCtesToSql(ins.Ctes, ins.SelectSource)
            : null;
        CheckInsertValueCount(ins, targets, selectSql, schema);
        ReturnedRows.EmitOpen(ins.Returning, b);
        var ctx = new CompileContext { Builder = b, Schema = schema };
        if (selectSql == null && ins.Ctes is { Count: > 0 })
            SetupDmlCtes(ins.Ctes, [], ctx, b, schema, 200);
        int columnCount = view.Columns.Count;
        int rowBase = ctx.AllocTemp(columnCount);

        void EmitViewRow(Action<int, int> loadValue)
        {
            for (int i = 0; i < columnCount; i++)
                b.AddOp2(Opcode.Null, 0, rowBase + i);
            for (int position = 0; position < targets.Count; position++)
            {
                if (targets[position] >= 0)
                    loadValue(position, rowBase + targets[position]);
            }

            int rowDone = b.MakeLabel();
            TriggerCompiler.EmitTriggers(view, TriggerEvent.Insert, TriggerTiming.InsteadOf, schema, b, rowDone,
                newRowBase: rowBase, nCols: columnCount);
            EmitReturnedViewRow(ins.Returning, view, rowBase, ctx);
            b.ResolveLabel(rowDone);
        }

        if (ins.DefaultValues)
        {
            EmitViewRow(static (_, _) => { });
        }
        else if (ins.Values != null)
        {
            foreach (var row in ins.Values)
                EmitViewRow((position, register) => ExprCompiler.Compile(row[position], register, ctx));
        }
        else if (selectSql != null)
        {
            EmitInsertSelectLoop(selectSql, targets.Count, b, EmitViewRow);
        }

        ReturnedRows.EmitReturn(ins.Returning, b);
        b.AddOp0(Opcode.Halt);
        SetReturningColumnNames(b, ins.Returning, view);
    }

    private static bool UpsertTargetIsRowid(UpsertClause clause, string keyName)
        => clause.Target is [{ Kind: ExprKind.Column or ExprKind.Rowid } target] &&
           (SqlIdentifier.Equals(target.Name, keyName) || IsRowidName(target.Name ?? "rowid"));

    private static bool UpsertTargetIsIndex(UpsertClause clause, IndexInfo index)
    {
        List<Expr> target = clause.Target!;
        if (!index.Unique || index.Columns.Count != target.Count)
            return false;
        for (int i = 0; i < index.Columns.Count; i++)
        {
            int column = i;
            if (!target.Exists(expression => UpsertTargetIsIndexColumn(expression, index, column)))
                return false;
        }

        return index.WhereExpr == null ||
               (clause.TargetWhere != null && ExpressionText.Same(index.WhereExpr, ExpressionText.WithinTable(clause.TargetWhere, out _)));
    }

    private static bool UpsertTargetIsIndexColumn(Expr target, IndexInfo index, int column)
    {
        if (target.Collation != null &&
            !string.Equals(IndexInfo.CanonicalCollation(target.Collation), index.KeyCollation(column), StringComparison.Ordinal))
            return false;
        if (index.SourceColumnName(column) is { } name)
            return target.Kind == ExprKind.Column && SqlIdentifier.Equals(target.Name, name);
        return target.Kind != ExprKind.Column && index.ColumnExprs[column] is { } expression &&
               ExpressionText.Same(expression, ExpressionText.WithinTable(target, out _));
    }

    private static void CheckUpsertTargets(InsertStmt ins, TableInfo table, DatabaseSchema schema)
    {
        int rowidAlias = RowidAliasColumn(table);
        foreach (UpsertClause clause in ins.Upserts)
        {
            if (clause.Target == null)
                continue;
            foreach (Expr target in clause.Target)
            {
                if (target is { Kind: ExprKind.Column, Name: { } column } && table.ColumnIndex(column) < 0 &&
                    (table.WithoutRowid || !IsRowidName(column)))
                    throw new SatsaviException($"no such column: {column}");
            }

            if ((!table.WithoutRowid || rowidAlias >= 0) &&
                UpsertTargetIsRowid(clause, rowidAlias >= 0 ? table.Columns[rowidAlias].Name : "rowid"))
                continue;
            if (!schema.IndexesForTable(table).Any(index => UpsertTargetIsIndex(clause, index)))
                throw new SatsaviException("ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint");
        }
    }

    private static string QualifiedTableName(string? schemaName, string tableName)
        => schemaName == null ? tableName : $"{schemaName}.{tableName}";

    private static List<int> ResolveInsertTargets(InsertStmt ins, TableInfo table)
    {
        var targets = new List<int>();
        if (ins.Columns == null)
        {
            for (int i = table.IsFts5 ? 1 : 0; i < table.Columns.Count; i++)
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

        IgnoreRepeatedTargets(targets, SchemaObjectFactory.RowidAliasColumn(table));
        return targets;
    }

    private static void IgnoreRepeatedTargets(List<int> targets, int rowidAlias)
    {
        int rowidPosition = targets.FindLastIndex(target => target == ExplicitRowidTarget || target == rowidAlias && rowidAlias >= 0);
        for (int i = 0; i < targets.Count; i++)
        {
            bool writesRowid = targets[i] == ExplicitRowidTarget || targets[i] == rowidAlias;
            if (writesRowid ? i != rowidPosition : targets.IndexOf(targets[i]) < i)
                targets[i] = IgnoredTarget;
        }
    }

    private static bool IsRowidName(string name)
        => SqlIdentifier.Equals(name, "rowid") ||
           SqlIdentifier.Equals(name, "_rowid_") ||
           SqlIdentifier.Equals(name, "oid");

    private static void CheckInsertValueCount(InsertStmt ins, List<int> targets, string? selectSql, DatabaseSchema schema)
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

        if (supplied == targets.Count)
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

    private static bool CanSkipInsertStatementJournal(
        InsertStmt ins, TableInfo table, IReadOnlyList<IndexInfo> indexes, DatabaseSchema schema)
    {
        if (table.IsFts5 || table.IsRTree || table.Autoincrement)
            return false;
        bool singleRow = ins.DefaultValues || ins.Values is { Count: 1 };
        if (!singleRow || ins.SelectSource != null || ins.Returning is { Count: > 0 } ||
            ReplacesOnConflict(ins.OnConflict, table, indexes) || ins.Upserts.Exists(static clause => !clause.DoNothing) ||
            schema.HasTriggerForTable(table, TriggerEvent.Insert) ||
            (schema.ForeignKeysEnabled && table.ForeignKeys.Count > 0))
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

    private static int RowidConflictCode(TableInfo table)
    {
        if (table.IsRTree || table.IsFts5)
            return (int)ResultCode.Constraint;
        return RowidAliasColumn(table) >= 0 ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintRowId;
    }

    private static int RowidAliasColumn(TableInfo table)
        => SchemaObjectFactory.RowidAliasColumn(table);
}
