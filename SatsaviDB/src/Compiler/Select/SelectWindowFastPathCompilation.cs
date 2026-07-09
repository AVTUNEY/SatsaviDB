using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool TryCompileStreamingBoundedRowsSumWindow(
        Select sel,
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            ctx.Tables.Count != 1 ||
            resultExprs.Count != 2)
        {
            return false;
        }

        var (_, table, _) = ctx.Tables[0];
        if (table.RootPage <= 0 || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        int rowidResultIndex = -1;
        int sumResultIndex = -1;
        Expr? sumArg = null;
        int preceding = 0;
        int following = 0;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsRowidProjection(expr, table))
            {
                if (rowidResultIndex >= 0)
                    return false;
                rowidResultIndex = i;
                continue;
            }

            if (TryGetBoundedRowsSumWindow(expr, table, ctx, out var arg, out preceding, out following))
            {
                if (sumResultIndex >= 0)
                    return false;
                sumResultIndex = i;
                sumArg = arg;
                continue;
            }

            return false;
        }

        if (rowidResultIndex < 0 || sumResultIndex < 0 || sumArg?.Kind != ExprKind.Column || sumArg.Name == null)
            return false;

        int amountCol = table.ColumnIndex(sumArg.Name);
        if (amountCol < 0)
            return false;
        string? amountType = table.Columns[amountCol].TypeName;
        if (amountType == null || amountType.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        int currentCursor = cursorCount++;
        b.AllocCursor(currentCursor + 1);
        b.AddOp3(Opcode.OpenRead, currentCursor, rootPage, 0);

        int haltLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, currentCursor, haltLabel);

        int limitReg = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            b.AddOp2(Opcode.IfNot, limitReg, haltLabel);
        }

        int stateReg = ctx.AllocTemp(8);
        b.AddOp2(Opcode.Integer, 0, stateReg);
        b.AddOp4(Opcode.MovingSumRowsResult, currentCursor, 2, haltLabel,
            new P4Union
            {
                P = new MovingSumRowsSpec
                {
                    LeadCursor = -1,
                    TrailCursor = -1,
                    AmountColumn = amountCol,
                    Preceding = preceding,
                    Following = following,
                    LimitReg = limitReg,
                    RowidResultIndex = rowidResultIndex,
                    SumResultIndex = sumResultIndex,
                    StateReg = stateReg
                }
            },
            P4Type.MovingSumRowsSpec);
        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }
        return true;
    }

    private static bool TryGetBoundedRowsSumWindow(
        Expr? expr,
        TableInfo table,
        CompileContext ctx,
        out Expr? arg,
        out int preceding,
        out int following)
    {
        arg = null;
        preceding = 0;
        following = 0;

        if (expr == null ||
            expr.Kind != ExprKind.Function ||
            expr.Over == null ||
            expr.Filter != null ||
            expr.Distinct ||
            !string.Equals(expr.Name, "SUM", StringComparison.OrdinalIgnoreCase) ||
            expr.Args is not { Count: 1 })
        {
            return false;
        }

        var spec = expr.Over;
        if (spec.PartitionBy is { Count: > 0 } ||
            spec.OrderBy is not { Count: 1 } ||
            spec.OrderBy[0].Desc ||
            !IsRowidOrderedExpr(spec.OrderBy[0].Expr, ctx, table) ||
            spec.FrameType != WindowFrameType.Rows ||
            spec.FrameStart != WindowFrameBound.Preceding ||
            spec.FrameEnd != WindowFrameBound.Following ||
            spec.FrameStartOffset is not { Kind: ExprKind.Lit_Int } ||
            spec.FrameEndOffset is not { Kind: ExprKind.Lit_Int } ||
            spec.FrameStartOffset.IntVal < 0 ||
            spec.FrameEndOffset.IntVal < 0 ||
            spec.FrameStartOffset.IntVal > int.MaxValue ||
            spec.FrameEndOffset.IntVal > int.MaxValue)
        {
            return false;
        }

        arg = expr.Args[0];
        if (arg.Kind != ExprKind.Column || arg.Name == null)
            return false;
        var (_, _, colInfo) = ctx.ResolveColumnFull(arg.TableName, arg.Name);
        if (colInfo == null || !ReferenceEquals(colInfo, table.FindColumn(arg.Name)))
            return false;

        preceding = (int)spec.FrameStartOffset.IntVal;
        following = (int)spec.FrameEndOffset.IntVal;
        return true;
    }
}
