using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool TryEmitCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        int indexCursor,
        int rowidReg,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            int indexColumn = -1;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    indexColumn = k;
                    break;
                }
            }
            if (indexColumn < 0)
                return false;
        }

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression!;
            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            {
                b.AddOp2(Opcode.SCopy, rowidReg, resultBase + i);
                continue;
            }

            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    b.AddOp3(Opcode.Column, indexCursor, k, resultBase + i);
                    break;
                }
            }
        }

        return true;
    }

    private static bool CanUseCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        CompileContext ctx)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            bool found = false;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return false;
        }

        return true;
    }

    private static Dictionary<(int Cursor, int Column), int> EmitCoveredIndexColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        int rowidReg,
        CompileContext ctx,
        VdbeBuilder b,
        HashSet<int>? requiredTableColumns = null,
        Dictionary<(int Cursor, int Column), int>? existingColumnRegs = null)
    {
        var columnRegs = existingColumnRegs != null
            ? new Dictionary<(int Cursor, int Column), int>(existingColumnRegs)
            : new Dictionary<(int Cursor, int Column), int>(index.Columns.Count + 1);

        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsIntegerPrimaryKey(table.Columns[i]))
            {
                if (requiredTableColumns == null || requiredTableColumns.Contains(i))
                    columnRegs[(tableCursor, i)] = rowidReg;
                break;
            }
        }

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;
            if (requiredTableColumns != null && !requiredTableColumns.Contains(tableColumn))
                continue;
            if (columnRegs.ContainsKey((tableCursor, tableColumn)))
                continue;

            int reg = ctx.AllocTemp();
            b.AddOp3(Opcode.Column, indexCursor, k, reg);
            columnRegs[(tableCursor, tableColumn)] = reg;
        }

        return columnRegs;
    }

    private static bool TryGetContiguousCachedProjectionBase(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int baseReg)
    {
        baseReg = -1;
        if (columnRegs == null || resultExprs.Count == 0)
            return false;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column)
                return false;

            var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
            if (colInfo?.IsGenerated == true && !colInfo.IsStored)
                return false;
            if (!columnRegs.TryGetValue((cursor, col), out int reg))
                return false;

            if (i == 0)
                baseReg = reg;
            else if (reg != baseReg + i)
                return false;
        }

        return true;
    }

    private static bool TryGetTwoCachedProjectionRegs(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int firstReg,
        out int secondReg)
    {
        firstReg = -1;
        secondReg = -1;
        if (columnRegs == null || resultExprs.Count != 2)
            return false;

        if (!TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, columnRegs, out firstReg))
            return false;

        return TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, columnRegs, out secondReg);
    }

    private static bool TryGetCachedProjectionReg(
        Expr? expr,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        out int reg)
    {
        reg = -1;
        if (expr?.Kind != ExprKind.Column)
            return false;

        var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (colInfo?.IsGenerated == true && !colInfo.IsStored)
            return false;

        return columnRegs.TryGetValue((cursor, col), out reg);
    }

    private static Dictionary<(int Cursor, int Column), int>? BuildIndexPrefixColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        QueryPlan plan,
        int keyReg)
    {
        if (keyReg < 0)
            return null;

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        if (prefixCount == 0 && plan.Type == QueryPlan.PlanType.IndexEquality && plan.EqualityTerm != null)
            prefixCount = 1;
        if (prefixCount <= 0)
            return null;

        Dictionary<(int Cursor, int Column), int>? columnRegs = null;
        int usablePrefix = Math.Min(prefixCount, index.Columns.Count);
        for (int k = 0; k < usablePrefix; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;

            columnRegs ??= new Dictionary<(int Cursor, int Column), int>(usablePrefix);
            columnRegs[(tableCursor, tableColumn)] = keyReg + k;
        }

        return columnRegs;
    }

    private static Dictionary<string, int>? HoistStringLiteralRegs(Expr? expr, CompileContext ctx, VdbeBuilder b)
    {
        Dictionary<string, int>? literalRegs = null;

        void Visit(Expr? e)
        {
            if (e == null)
                return;

            if (e.Kind == ExprKind.Lit_String)
            {
                string value = e.StrVal ?? "";
                literalRegs ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (!literalRegs.ContainsKey(value))
                {
                    int reg = ctx.AllocTemp();
                    b.AddOp4Str(Opcode.String8, 0, reg, 0, value);
                    literalRegs[value] = reg;
                }
                return;
            }

            if (e.Args == null)
                return;
            for (int i = 0; i < e.Args.Count; i++)
                Visit(e.Args[i]);
        }

        Visit(expr);
        return literalRegs;
    }

    private static bool TryEmitJumpIfFalseWithHoistedStringLiterals(
        Expr expr,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int>? literalRegs)
    {
        if (literalRegs == null || expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[0], falseLabel, ctx, columnRegs, literalRegs) &&
                   TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[1], falseLabel, ctx, columnRegs, literalRegs);
        }

        if (!TryGetCachedStringComparison(expr.Args[0], expr.Args[1], op, ctx, columnRegs, literalRegs,
                out int columnReg, out int literalReg, out var falseOp) &&
            !TryGetCachedStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), ctx, columnRegs, literalRegs,
                out columnReg, out literalReg, out falseOp))
        {
            return false;
        }

        int addr = ctx.Builder.AddOp3(falseOp, columnReg, falseLabel, literalReg);
        ctx.Builder.Vdbe.AOp[addr].P5 = 0x10;
        return true;
    }

    private static bool TryEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        int falseLabel,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitCoveredIndexStringJumpIfFalse(expr.Args[0], falseLabel, index, table, tableCursor, indexCursor, ctx) &&
                   TryEmitCoveredIndexStringJumpIfFalse(expr.Args[1], falseLabel, index, table, tableCursor, indexCursor, ctx);
        }

        if (!TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                out int indexColumn, out var literalValue) &&
            !TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                out indexColumn, out literalValue))
        {
            return false;
        }

        ctx.Builder.AddOp4(Opcode.IndexColumnStringNe, indexCursor, falseLabel, indexColumn,
            new P4Union { Blob = Encoding.UTF8.GetBytes(literalValue) }, P4Type.Blob);
        return true;
    }

    private static bool CanEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return CanEmitCoveredIndexStringJumpIfFalse(expr.Args[0], index, table, tableCursor, ctx) &&
                   CanEmitCoveredIndexStringJumpIfFalse(expr.Args[1], index, table, tableCursor, ctx);
        }

        return TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                   out _, out _) ||
               TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                   out _, out _);
    }

    private static bool TryGetCoveredIndexStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        out int indexColumn,
        out string literalValue)
    {
        indexColumn = -1;
        literalValue = "";
        if (op is not ("=" or "==") ||
            columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, _, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (cursor != tableCursor || columnInfo == null || columnInfo.Collation != null)
            return false;

        int tableColumn = table.Columns.IndexOf(columnInfo);
        if (tableColumn < 0)
            return false;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            int candidateTableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (candidateTableColumn == tableColumn)
            {
                indexColumn = k;
                break;
            }
        }

        literalValue = literalExpr.StrVal ?? "";
        return indexColumn >= 0;
    }

    private static bool TryGetCachedStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int> literalRegs,
        out int columnReg,
        out int literalReg,
        out Opcode falseOp)
    {
        columnReg = -1;
        literalReg = -1;
        falseOp = (Opcode)0;

        if (columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, column, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (columnInfo == null || columnInfo.Collation != null)
            return false;
        if (!columnRegs.TryGetValue((cursor, column), out columnReg))
            return false;
        if (!literalRegs.TryGetValue(literalExpr.StrVal ?? "", out literalReg))
            return false;

        falseOp = op switch
        {
            "=" or "==" => Opcode.Ne,
            "!=" or "<>" => Opcode.Eq,
            _ => (Opcode)0
        };
        return falseOp != 0;
    }

    private static string FlipPredicateComparisonOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op
    };

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        IEnumerable<Expr?> expressions)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        foreach (var expression in expressions)
            Visit(expression);

        return columns;
    }

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        List<OrderByItem>? orderBy,
        Expr? extra1 = null,
        Expr? extra2 = null,
        Expr? extra3 = null,
        List<Expr>? groupBy = null)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        for (int i = 0; i < resultExprs.Count; i++)
            Visit(resultExprs[i].Expression);
        if (groupBy != null)
            for (int i = 0; i < groupBy.Count; i++)
                Visit(groupBy[i]);
        if (orderBy != null)
            for (int i = 0; i < orderBy.Count; i++)
                Visit(orderBy[i].Expr);
        Visit(extra1);
        Visit(extra2);
        Visit(extra3);

        return columns;
    }

    private static bool CanEvaluatePredicateFromCoveredIndex(
        IndexInfo index,
        TableInfo table,
        Expr? expr,
        CompileContext ctx)
    {
        if (expr == null)
            return true;

        switch (expr.Kind)
        {
            case ExprKind.Column:
                return IsCoveredColumnRef(index, table, expr, ctx);

            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
            case ExprKind.Lit_Null:
            case ExprKind.Variable:
                return true;

            case ExprKind.Binary:
                if (expr.Args == null || expr.Args.Count != 2)
                    return false;
                string op = expr.Name ?? "";
                if (!IsCoveredPredicateBinaryOp(op))
                    return false;
                return CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[0], ctx) &&
                       CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[1], ctx);

            default:
                return false;
        }
    }

    private static bool IsCoveredPredicateBinaryOp(string op)
        => string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(op, "OR", StringComparison.OrdinalIgnoreCase) ||
           op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=";

    private static bool IsCoveredColumnRef(IndexInfo index, TableInfo table, Expr expr, CompileContext ctx)
    {
        if (expr.Name == null)
            return false;

        if (expr.TableName != null)
        {
            bool tableMatches = false;
            foreach (var (alias, ti, _) in ctx.Tables)
            {
                if (!ReferenceEquals(ti, table))
                    continue;
                tableMatches =
                    string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                break;
            }
            if (!tableMatches)
                return false;
        }

        var colInfo = table.Columns.FirstOrDefault(c =>
            string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
        if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            return true;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
