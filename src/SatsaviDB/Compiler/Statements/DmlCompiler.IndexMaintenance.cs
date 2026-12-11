using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private static int EmitIndexKeyFromRow(
        IndexInfo index,
        int rowBaseReg,
        int rowColumnCount,
        int rowidReg,
        CompileContext ctx,
        TableInfo? table,
        string tableName)
    {
        var b = ctx.Builder;
        int keyColumnCount = index.Columns.Count;
        int keyReg = ctx.AllocTemp(keyColumnCount + 1);
        CompileContext? rowContext = null;
        for (int ki = 0; ki < keyColumnCount; ki++)
        {
            var columnExpr = ki < index.ColumnExprs.Count ? index.ColumnExprs[ki] : null;
            if (columnExpr != null)
            {
                rowContext ??= CreateRowContext(ctx, rowBaseReg, table, tableName);
                ExprCompiler.Compile(columnExpr, keyReg + ki, rowContext);
                continue;
            }

            int columnIndex = ki < index.ColumnIndexes.Count ? index.ColumnIndexes[ki] : ki;
            if (columnIndex < 0 || columnIndex >= rowColumnCount)
                columnIndex = 0;
            b.AddOp2(Opcode.SCopy, rowBaseReg + columnIndex, keyReg + ki);
        }

        b.AddOp2(Opcode.SCopy, rowidReg, keyReg + keyColumnCount);
        return keyReg;
    }

    private static int EmitSkipUnlessRowInIndex(
        IndexInfo index,
        int rowBaseReg,
        CompileContext ctx,
        TableInfo? table,
        string tableName)
    {
        if (index.WhereExpr == null)
            return -1;

        int predicateReg = ctx.AllocTemp();
        ExprCompiler.Compile(index.WhereExpr, predicateReg, CreateRowContext(ctx, rowBaseReg, table, tableName));
        return ctx.Builder.AddOp3(Opcode.IfNot, predicateReg, 0, 0);
    }

    private static void EmitIndexEntryWrite(
        Opcode opcode,
        int indexCursor,
        IndexInfo index,
        int rowBaseReg,
        int rowColumnCount,
        int rowidReg,
        CompileContext ctx,
        TableInfo? table,
        string tableName)
    {
        int skip = EmitSkipUnlessRowInIndex(index, rowBaseReg, ctx, table, tableName);
        int keyReg = EmitIndexKeyFromRow(index, rowBaseReg, rowColumnCount, rowidReg, ctx, table, tableName);
        ctx.Builder.AddOp3(opcode, indexCursor, keyReg, index.Columns.Count);
        if (skip >= 0)
            ctx.Builder.JumpHere(skip);
    }

    private static CompileContext CreateRowContext(CompileContext ctx, int rowBaseReg, TableInfo? table, string tableName)
        => new(ctx) { RowBaseReg = rowBaseReg, RowTable = table, RowTableName = tableName };

    private static bool IndexDependsOnAnyColumn(IndexInfo index, System.Collections.Generic.ISet<string> columns)
    {
        if (IndexUsability.HasExpressionColumns(index) || index.WhereExpr != null)
            return true;

        for (int j = 0; j < index.Columns.Count; j++)
        {
            if (columns.Contains(index.Columns[j]))
                return true;
        }

        return false;
    }
}
