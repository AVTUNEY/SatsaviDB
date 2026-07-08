using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static class PhysicalPlanCompiler
{
    private const string Marker = "physical-plan compiler";

    private enum AccessKind
    {
        TableScan,
        RowidSeek,
        RowidRangeScan,
        IndexScan,
        IndexSeek,
        IndexRangeScan,
    }

    public static bool TryCompile(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        if (!CanCompileSimpleTableProjection(select))
            return false;

        BoundSelect bound;
        PhysicalPlanNode physical;
        try
        {
            bound = new Binder(schema).BindSelect(select);
            physical = LogicalPhysicalPlanBuilder.Build(bound, schema);
        }
        catch (SatsaviException)
        {
            return false;
        }

        if (!TryMatchSimpleProjectionAccess(physical, out var accessNode, out var accessKind))
            return false;

        var from = select.From[0];
        var table = schema.FindTable(from.TableName!, from.SchemaName ?? "main");
        if (table == null || table != accessNode.Table)
            return false;
        if (table.RootPage <= 0 || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        var projectedColumns = new List<ColumnInfo>(select.Columns.Count);
        var projectedColumnIndexes = new HashSet<int>();
        foreach (var column in select.Columns)
        {
            if (column.Expression?.Kind != ExprKind.Column || column.Expression.Name == null)
                return false;

            if (column.Expression.TableName != null &&
                !string.Equals(column.Expression.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(column.Expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var tableColumn = table.FindColumn(column.Expression.Name);
            if (tableColumn == null)
                return false;
            if (tableColumn.IsGenerated || tableColumn.DefaultExpr != null)
                return false;
            if (!projectedColumnIndexes.Add(tableColumn.Index))
                return false;

            projectedColumns.Add(tableColumn);
        }

        switch (accessKind)
        {
            case AccessKind.TableScan:
                EmitSimpleTableProjection(select, table, projectedColumns, b, schema);
                return true;
            case AccessKind.RowidSeek:
                if (accessNode.AccessPath?.EqualityTerm == null)
                    return false;
                EmitSimpleRowidSeekProjection(select, table, projectedColumns, accessNode.AccessPath, b, schema);
                return true;
            case AccessKind.RowidRangeScan:
                if (accessNode.AccessPath == null)
                    return false;
                EmitSimpleRowidRangeProjection(select, table, projectedColumns, accessNode.AccessPath, b, schema);
                return true;
            case AccessKind.IndexScan:
                if (accessNode.AccessPath?.IndexName == null)
                    return false;
                EmitSimpleIndexScanProjection(select, table, projectedColumns, accessNode.AccessPath, b, schema);
                return true;
            case AccessKind.IndexSeek:
                if (accessNode.AccessPath == null)
                    return false;
                EmitSimpleIndexSeekProjection(select, table, projectedColumns, accessNode.AccessPath, b, schema);
                return true;
            case AccessKind.IndexRangeScan:
                if (accessNode.AccessPath == null)
                    return false;
                EmitSimpleIndexRangeProjection(select, table, projectedColumns, accessNode.AccessPath, b, schema);
                return true;
            default:
                return false;
        }
    }

    private static bool CanCompileSimpleTableProjection(Select select)
    {
        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.Limit != null ||
            select.Offset != null ||
            select.WindowDefs is { Count: > 0 })
        {
            return false;
        }

        if (select.From.Count != 1 || select.Columns.Count == 0)
            return false;
        if (select.OrderBy is { Count: > 0 } && select.Where != null)
            return false;

        var from = select.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null)
                return false;
        }

        return true;
    }

    private static bool TryMatchSimpleProjectionAccess(
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;
        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var child = node.Children[0];
        if (child.Kind == PhysicalPlanKind.Filter)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.TableScan && child.Table != null)
        {
            accessNode = child;
            accessKind = AccessKind.TableScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidSeek &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidEquality &&
            child.AccessPath.EqualityTerm != null)
        {
            accessNode = child;
            accessKind = AccessKind.RowidSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidRange &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.RowidRangeScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.FullScan &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexSeek &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexEquality &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexRange &&
            child.AccessPath.IndexName != null &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.IndexRangeScan;
            return true;
        }

        return false;
    }

    private static void EmitSimpleTableProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        if (select.Where != null)
        {
            var ctx = new CompileContext
            {
                Builder = b,
                Schema = schema
            };
            ctx.Tables.Add((select.From[0].Alias ?? select.From[0].TableName, table, cursor));

            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitProjectedColumns(projectedColumns, cursor, b);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidSeekProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int rowidReg = ctx.AllocTemp();
        ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

        int endLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null && accessPath.RemainingTerms.Count > 0)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitProjectedColumns(projectedColumns, cursor, b);
        b.ResolveLabel(skipRowLabel);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int endLabel = b.MakeLabel();

        if (accessPath.LowerBound != null)
        {
            int lowerReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
            b.AddOp4Int(accessPath.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, cursor, endLabel, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
        }

        int upperReg = -1;
        if (accessPath.UpperBound != null)
        {
            upperReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg, ctx);
        }

        int loopTop = b.Vdbe.NOp;
        int currentRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Rowid, cursor, currentRowidReg);
        if (upperReg >= 0)
        {
            var stopOpcode = accessPath.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(stopOpcode, currentRowidReg, endLabel, upperReg);
        }

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitProjectedColumns(projectedColumns, cursor, b);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexSeekProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        OpenReadTable(table, tableCursor, b);
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, accessPath.IndexName!);

        var ctx = CreateSingleTableContext(select, table, tableCursor, b, schema);
        int keyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        if (keyCols == 0)
            keyCols = 1;
        int keyReg = ctx.AllocTemp(keyCols);
        CompileIndexEqualityKey(accessPath, keyReg, ctx);

        int endLabel = b.MakeLabel();
        b.AddOp4Int(Opcode.SeekGE, indexCursor, endLabel, keyReg, keyCols);

        int loopTop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, indexCursor, endLabel, keyReg, keyCols);

        int rowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
        int skipRowLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);

        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitProjectedColumns(projectedColumns, tableCursor, b);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexScanProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        OpenReadTable(table, tableCursor, b);
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, accessPath.IndexName!);

        var ctx = CreateSingleTableContext(select, table, tableCursor, b, schema);
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int rowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
        int skipRowLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);

        EmitProjectedColumns(projectedColumns, tableCursor, b);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void CompileIndexEqualityKey(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.IndexPrefixTerms is { Count: > 0 })
        {
            CompileIndexPrefix(accessPath, destReg, ctx);
        }
        else
        {
            ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, destReg, ctx);
        }
    }

    private static void EmitSimpleIndexRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        OpenReadTable(table, tableCursor, b);
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, accessPath.IndexName!);

        var ctx = CreateSingleTableContext(select, table, tableCursor, b, schema);
        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        int keyCols = prefixKeyCols + 1;
        int keyReg = ctx.AllocTemp(keyCols);

        int endLabel = b.MakeLabel();
        if (accessPath.LowerBound != null)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
            var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
            b.AddOp4Int(seekOp, indexCursor, endLabel, keyReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, endLabel, keyReg, prefixKeyCols);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }

        int loopTop = b.Vdbe.NOp;
        if (accessPath.UpperBound != null)
        {
            int upperReg = ctx.AllocTemp(keyCols);
            CompileIndexPrefix(accessPath, upperReg, ctx);
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
            var stopOp = accessPath.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
            b.AddOp4Int(stopOp, indexCursor, endLabel, upperReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(accessPath, prefixStopReg, ctx);
            b.AddOp4Int(Opcode.IdxGT, indexCursor, endLabel, prefixStopReg, prefixKeyCols);
        }

        int rowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
        int skipRowLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);

        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitProjectedColumns(projectedColumns, tableCursor, b);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void CompileIndexPrefix(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < accessPath.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(accessPath.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static CompileContext CreateSingleTableContext(
        Select select,
        TableInfo table,
        int cursor,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        var ctx = new CompileContext
        {
            Builder = b,
            Schema = schema
        };
        ctx.Tables.Add((select.From[0].Alias ?? select.From[0].TableName, table, cursor));
        return ctx;
    }

    private static void OpenReadTable(TableInfo table, int cursor, VdbeBuilder b)
    {
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
    }

    private static void EmitProjectedColumns(
        IReadOnlyList<ColumnInfo> projectedColumns,
        int cursor,
        VdbeBuilder b)
    {
        int resultBase = b.AllocReg(projectedColumns.Count);
        for (int i = 0; i < projectedColumns.Count; i++)
        {
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumns[i]))
                b.AddOp2(Opcode.Rowid, cursor, resultBase + i);
            else
                b.AddOp3(Opcode.Column, cursor, projectedColumns[i].Index, resultBase + i);
        }
        b.AddOp2(Opcode.ResultRow, resultBase, projectedColumns.Count);
    }

    private static void SetColumnNames(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        VdbeBuilder b)
    {
        b.SetNumCols(projectedColumns.Count);
        for (int i = 0; i < projectedColumns.Count; i++)
        {
            string name = select.Columns[i].Alias ?? projectedColumns[i].Name;
            b.SetColName(i, 0, name);
        }
    }
}
