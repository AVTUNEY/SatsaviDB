using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

internal static class CompoundSelectCompiler
{
    internal static void Compile(Select sel, VdbeBuilder b, DatabaseSchema schema)
        => CompileCompound(sel, b, schema);

    private static void CompileCompound(Select rightmost, VdbeBuilder b, DatabaseSchema schema)
    {

        var branches = new List<(Select Sel, CompoundOp Op)>();
        for (var cur = rightmost; cur != null; cur = cur.Prior)
            branches.Add((cur, cur.CompoundOp));
        branches.Reverse();

        int nCols = branches[0].Sel.Columns.Count;
        var orderBy = rightmost.OrderBy;
        var limitExpr = rightmost.Limit;
        var offsetExpr = rightmost.Offset;
        bool hasOrderBy = orderBy != null && orderBy.Count > 0;

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };

        const int outCsr = 0;
        int sortCsr = hasOrderBy ? 1 : -1;

        bool hasIntersectOrExcept = branches.Any(br =>
            br.Op == CompoundOp.Intersect || br.Op == CompoundOp.Except);

        bool canStreamUnion = !hasOrderBy &&
                             !hasIntersectOrExcept &&
                             !rightmost.Distinct &&
                             branches.All(br => br.Sel.From.Count > 0) &&
                             branches.Skip(1).All(br => br.Op == CompoundOp.UnionAll);

        if (canStreamUnion)
        {
            b.AllocCursor(1);
            CompileStreamingUnion(branches, b, ctx, nCols, limitExpr, offsetExpr);
            return;
        }

        b.AllocCursor(hasOrderBy ? 2 : 1);
        b.AddOp2(Opcode.OpenEphemeral, outCsr, nCols);




        var savedOrderBy = rightmost.OrderBy;
        var savedLimit = rightmost.Limit;
        var savedOffset = rightmost.Offset;
        rightmost.OrderBy = null;
        rightmost.Limit = null;
        rightmost.Offset = null;

        if (!hasIntersectOrExcept)
        {


            string firstSql = StatementSerializer.SelectBranchToSql(branches[0].Sel);
            b.AddOp4Str(Opcode.SubQueryEval, outCsr, 0, 0, firstSql);
            for (int i = 1; i < branches.Count; i++)
            {
                string branchSql = StatementSerializer.SelectBranchToSql(branches[i].Sel);
                int mode = branches[i].Op == CompoundOp.Union ? 7 : 0;
                b.AddOp4Str(Opcode.SubQueryEval, outCsr, mode, 0, branchSql);
            }
        }
        else
        {

            string firstSql = StatementSerializer.SelectBranchToSql(branches[0].Sel);
            b.AddOp4Str(Opcode.SubQueryEval, outCsr, 1, 0, firstSql);

            for (int i = 1; i < branches.Count; i++)
            {
                string branchSql = StatementSerializer.SelectBranchToSql(branches[i].Sel);
                int mode = branches[i].Op == CompoundOp.Intersect ? 5
                         : branches[i].Op == CompoundOp.Except ? 6
                         : branches[i].Op == CompoundOp.Union ? 7
                         : 0;
                b.AddOp4Str(Opcode.SubQueryEval, outCsr, mode, 0, branchSql);
            }
        }


        rightmost.OrderBy = savedOrderBy;
        rightmost.Limit = savedLimit;
        rightmost.Offset = savedOffset;


        int limitReg = -1, offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(offsetExpr, offsetReg, ctx);
        }

        int haltLabel = b.MakeLabel();

        if (hasOrderBy)
        {
            int nOrderBy = orderBy!.Count;
            var descFlags = new int[nOrderBy];
            for (int k = 0; k < nOrderBy; k++)
                descFlags[k] = orderBy[k].Desc ? 1 : 0;

            if (limitExpr is { Kind: ExprKind.Lit_Int, IntVal: > 0 } && offsetExpr == null)
            {
                var sortMeta = new SortMetadata
                {
                    SorterCursor = sortCsr,
                    UseExternalSort = true,
                    Limit = (int)limitExpr.IntVal,
                    SortColumnCount = nOrderBy,
                    SortDescending = descFlags.Length > 0 && descFlags[0] == 1
                };
                b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                b.Vdbe.SortMetadata[sortCsr] = sortMeta;
            }

            b.AddOp4(Opcode.SorterOpen, sortCsr, nOrderBy, 0,
                     new P4Union { Ai = descFlags }, P4Type.IntArray);


            int scanEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, outCsr, scanEnd);
            int scanTop = b.Vdbe.NOp;

            int sortBase = ctx.AllocTemp(nOrderBy + nCols);

            for (int k = 0; k < nCols; k++)
                b.AddOp3(Opcode.Column, outCsr, k, sortBase + nOrderBy + k);

            for (int k = 0; k < nOrderBy; k++)
            {
                int colIdx = ResolveCompoundOrderByCol(orderBy[k].Expr, branches[0].Sel.Columns);
                if (colIdx >= 0)
                    b.AddOp2(Opcode.SCopy, sortBase + nOrderBy + colIdx, sortBase + k);
                else
                    b.AddOp3(Opcode.Column, outCsr, Math.Min(k, nCols - 1), sortBase + k);
            }
            b.AddOp3(Opcode.SorterInsert, sortCsr, sortBase, nOrderBy + nCols);
            b.AddOp2(Opcode.Next, outCsr, scanTop);
            b.ResolveLabel(scanEnd);

            b.AddOp1(Opcode.SorterSort, sortCsr);
            b.AddOp2(Opcode.Rewind, sortCsr, haltLabel);
            int drainTop = b.Vdbe.NOp;

            int dataBase = ctx.AllocTemp(nCols);
            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                int skipRow = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipRow);
                b.ResolveLabel(dontSkip);
                b.AddOp3(Opcode.SorterData, sortCsr, dataBase, nCols);
                b.AddOp2(Opcode.ResultRow, dataBase, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                }
            }
            else
            {
                b.AddOp3(Opcode.SorterData, sortCsr, dataBase, nCols);
                b.AddOp2(Opcode.ResultRow, dataBase, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                }
            }
        }
        else
        {

            b.AddOp2(Opcode.Rewind, outCsr, haltLabel);
            int loopTop = b.Vdbe.NOp;

            int baseReg = ctx.AllocTemp(nCols);
            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                int skipRow = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipRow);
                b.ResolveLabel(dontSkip);
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, outCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                }
            }
            else
            {
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, outCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                }
            }
        }

        b.AddOp0(Opcode.Halt);

        b.SetNumCols(nCols);

        for (int i = 0; i < nCols; i++)
        {
            var rc = branches[0].Sel.Columns[i];
            string colName = rc.Alias ?? StatementSerializer.ExprToSql(rc.Expression);
            b.SetColName(i, 0, colName);
        }
    }

    private static void CompileStreamingUnion(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        int nCols,
        Expr limitExpr,
        Expr offsetExpr)
    {
        int limitReg = -1, offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(offsetExpr, offsetReg, ctx);
        }

        // haltLabel is the single exit point resolved ONCE after all branches.
        int haltLabel = b.MakeLabel();
        int baseReg = ctx.AllocTemp(nCols);
        const int streamCsr = 0;

        // The rightmost branch (last in the list) carries the LIMIT/OFFSET/ORDER BY from
        // the compound select.  Strip them before serializing each branch SQL so they don't
        // get embedded into the sub-query for that branch (they are applied here instead).
        var rightmost = branches[^1].Sel;
        var savedLimit  = rightmost.Limit;
        var savedOffset = rightmost.Offset;
        rightmost.Limit  = null;
        rightmost.Offset = null;

        for (int branchIdx = 0; branchIdx < branches.Count; branchIdx++)
        {
            string branchSql = StatementSerializer.SelectBranchToSql(branches[branchIdx].Sel);
            // Re-initialize the ephemeral cursor for this branch (clears rows from the previous branch).
            b.AddOp2(Opcode.OpenEphemeral, streamCsr, nCols);
            b.AddOp4Str(Opcode.SubQueryEval, streamCsr, 0, 0, branchSql);

            // If this branch is empty, skip to the next branch.
            int nextBranchLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, streamCsr, nextBranchLabel);
            int loopTop = b.Vdbe.NOp;

            if (offsetReg >= 0)
            {
                // skipToNext: both the "still in offset" path and the "normal post-emit" path
                // converge here before advancing the cursor.
                int skipToNext = b.MakeLabel();
                int dontSkip = b.MakeLabel();

                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);  // if offset==0, jump to emit
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipToNext);          // advance cursor without emitting

                b.ResolveLabel(dontSkip);
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, streamCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);

                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, haltLabel);

                b.ResolveLabel(skipToNext);
            }
            else
            {
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, streamCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);

                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, haltLabel);
            }

            b.AddOp2(Opcode.Next, streamCsr, loopTop);
            b.ResolveLabel(nextBranchLabel);
        }

        // Restore limit/offset so they remain in the AST for any later inspection.
        rightmost.Limit  = savedLimit;
        rightmost.Offset = savedOffset;

        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);

        for (int i = 0; i < nCols; i++)
        {
            var rc = branches[0].Sel.Columns[i];
            string colName = rc.Alias ?? StatementSerializer.ExprToSql(rc.Expression);
            b.SetColName(i, 0, colName);
        }
    }

    private static int ResolveCompoundOrderByCol(Expr obExpr, List<ResultColumn> cols)
        => SelectCompiler.ResolveCompoundOrderByCol(obExpr, cols);

}
