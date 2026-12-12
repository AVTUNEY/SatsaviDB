using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalDistinctIndexShortcut(
        Select sel,
        PhysicalResultShape resultShape,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        bool hasOrderBy,
        bool hasWindowFuncs,
        int limitReg,
        int limitZeroLabel,
        ref int cursorCount)
    {
        if (ctx.Tables.Count < 1)
            return false;

        var (_, tInfo, _) = ctx.Tables[0];
        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        bool distinctCanSatisfyOrder = !hasOrderBy || DistinctOrderByMatchesProjection(sel.OrderBy, resultExprs);
        if (!sel.Distinct ||
            hasWindowFuncs ||
            !distinctCanSatisfyOrder ||
            sel.Where != null ||
            (sel.GroupBy != null && sel.GroupBy.Count != 0) ||
            sel.Having != null ||
            sel.Offset != null)
        {
            return false;
        }

        var distinctColNames = new List<string>(nCols);
        var distinctCollations = new List<string?>(nCols);
        foreach (var rc in resultExprs)
        {
            if (rc.Expression?.Kind != ExprKind.Column || rc.Expression.Name == null || rc.Expression.Collation != null)
                return false;

            distinctColNames.Add(rc.Expression.Name);
            distinctCollations.Add(IndexInfo.CanonicalCollation(ExprCompiler.GetOrderByCollation(rc.Expression, ctx)));
        }

        if (distinctColNames.Count == 0)
            return false;

        IndexInfo? distinctIdx = FindDistinctCoveringIndex(schema, tInfo, distinctColNames, distinctCollations, hasOrderBy);
        if (distinctIdx == null)
            return false;

        int distIdxCsr = cursorCount++;
        b.AllocCursor(distIdxCsr + 1);
        b.AddOp4Str(Opcode.OpenIndex, distIdxCsr, 0, 0, distinctIdx.Name);

        int distExitLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, distIdxCsr, distExitLabel);

        int distLoopTop = b.Vdbe.NOp;
        int distKeyReg = ctx.AllocTemp(nCols);
        for (int i = 0; i < nCols; i++)
            b.AddOp3(Opcode.Column, distIdxCsr, i, distKeyReg + i);

        b.AddOp2(Opcode.ResultRow, distKeyReg, nCols);
        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, distExitLabel);

        b.AddOp4Int(Opcode.SeekGT, distIdxCsr, distExitLabel, distKeyReg, nCols);
        b.AddOp2(Opcode.Goto, 0, distLoopTop);

        b.ResolveLabel(distExitLabel);
        if (limitReg >= 0)
            b.ResolveLabel(limitZeroLabel);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }

        return true;
    }

    private static IndexInfo? FindDistinctCoveringIndex(
        DatabaseSchema schema,
        TableInfo table,
        List<string> distinctColNames,
        List<string?> distinctCollations,
        bool hasOrderBy)
    {
        foreach (var idx in schema.IndexesForTable(table))
        {
            if (idx.Columns.Count < distinctColNames.Count || !IndexUsability.IsFullColumnIndex(idx))
                continue;

            bool colsMatch = true;
            for (int k = 0; k < distinctColNames.Count; k++)
            {
                if (!SqlIdentifier.Equals(idx.Columns[k], distinctColNames[k]) ||
                    !string.Equals(idx.KeyCollation(k), distinctCollations[k], StringComparison.Ordinal))
                {
                    colsMatch = false;
                    break;
                }

                if (hasOrderBy && idx.Descending.Count > k && idx.Descending[k])
                {
                    colsMatch = false;
                    break;
                }
            }

            if (colsMatch)
                return idx;
        }

        return null;
    }
}
