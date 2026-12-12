using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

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

        EnsureSameColumnCounts(branches, rightmost.Ctes, schema);
        List<string> outputNames = OutputNames(branches[0].Sel, rightmost.Ctes, schema);
        int nCols = outputNames.Count;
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
                             (branches.All(br => br.Sel.From.Count > 0) || PhysicalSelectCompiler.ReadsRecursion(rightmost)) &&
                             branches.Skip(1).All(br => br.Op == CompoundOp.UnionAll);

        if (canStreamUnion && TryCompileRowidRangeUnionAll(branches, b, ctx, schema, nCols, limitExpr, offsetExpr))
            return;

        if (canStreamUnion)
        {
            b.AllocCursor(1);
            CompileStreamingUnion(branches, b, ctx, outputNames, limitExpr, offsetExpr);
            return;
        }

        bool canDirectDistinctUnion = !hasOrderBy &&
                                      !hasIntersectOrExcept &&
                                      !rightmost.Distinct &&
                                      branches.Count > 1 &&
                                      branches.Skip(1).All(br => br.Op == CompoundOp.Union);

        int[]? setCollations = SetOperationCollations(rightmost, branches, nCols, schema);

        if (setCollations == null && canDirectDistinctUnion && TryCompileSingleColumnDirectUnionDistinct(branches, b, ctx, schema, nCols, limitExpr, offsetExpr))
            return;

        if (setCollations == null &&
            !hasOrderBy &&
            hasIntersectOrExcept &&
            branches.Count == 2 &&
            branches[1].Op == CompoundOp.Intersect &&
            TryCompileSingleColumnIndexProbeIntersect(branches, b, ctx, schema, nCols, limitExpr, offsetExpr))
        {
            return;
        }

        if (setCollations == null &&
            !hasOrderBy &&
            hasIntersectOrExcept &&
            branches.Count == 2 &&
            branches[1].Op == CompoundOp.Except &&
            TryCompileSingleColumnIndexProbeExcept(branches, b, ctx, schema, nCols, limitExpr, offsetExpr))
        {
            return;
        }

        b.AllocCursor(hasOrderBy ? 2 : 1);
        if (setCollations == null)
            b.AddOp2(Opcode.OpenEphemeral, outCsr, nCols);
        else
            b.AddOp4(Opcode.OpenEphemeral, outCsr, nCols, 0, new P4Union { Ai = setCollations }, P4Type.IntArray);

        int representativeFlag = hasOrderBy ? VdbeExecutor.CompoundKeepsFirstPerBranch : 0;
        var savedOrderBy = rightmost.OrderBy;
        var savedLimit = rightmost.Limit;
        var savedOffset = rightmost.Offset;
        rightmost.OrderBy = null;
        rightmost.Limit = null;
        rightmost.Offset = null;

        if (!hasIntersectOrExcept)
        {


            bool needsDistinctAccumulator = branches.Skip(1).Any(br => br.Op == CompoundOp.Union);
            EmitBranchEval(b, ctx, outCsr, (needsDistinctAccumulator ? 1 : 0) | representativeFlag, branches[0].Sel, rightmost.Ctes);
            for (int i = 1; i < branches.Count; i++)
            {
                int mode = branches[i].Op == CompoundOp.Union ? 7 : 0;
                EmitBranchEval(b, ctx, outCsr, mode | representativeFlag, branches[i].Sel, rightmost.Ctes);
            }
        }
        else
        {

            EmitBranchEval(b, ctx, outCsr, 1 | representativeFlag, branches[0].Sel, rightmost.Ctes);

            for (int i = 1; i < branches.Count; i++)
            {
                int mode = branches[i].Op == CompoundOp.Intersect ? 5
                         : branches[i].Op == CompoundOp.Except ? 6
                         : branches[i].Op == CompoundOp.Union ? 7
                         : 0;
                EmitBranchEval(b, ctx, outCsr, mode | representativeFlag, branches[i].Sel, rightmost.Ctes);
            }
        }


        rightmost.OrderBy = savedOrderBy;
        rightmost.Limit = savedLimit;
        rightmost.Offset = savedOffset;


        int limitReg = -1, offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(offsetExpr, offsetReg, ctx);
        }

        int haltLabel = b.MakeLabel();

        if (hasOrderBy)
        {
            CompoundOrdering ordering = CompoundOrdering.Create(rightmost, branches, outputNames, schema);
            int nOrderBy = ordering.KeyCount;
            int[] descFlags = ordering.Descending;

            if (SqlCompilerUtilities.TryGetTopKRowCount(
                    limitExpr, offsetExpr, rightmost.WithTies, out int compoundTopKRowCount))
            {
                var sortMeta = new SortMetadata
                {
                    SorterCursor = sortCsr,
                    UseExternalSort = true,
                    Limit = compoundTopKRowCount,
                    SortColumnCount = nOrderBy,
                    SortDescending = descFlags.Length > 0 && descFlags[0] == 1
                };
                b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                b.Vdbe.SortMetadata[sortCsr] = sortMeta;
            }

            b.AddOp4(Opcode.SorterOpen, sortCsr, nOrderBy, 0,
                     new P4Union { Ai = descFlags, P = ordering.Collations }, P4Type.IntArray);


            int scanEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, outCsr, scanEnd);
            int scanTop = b.Vdbe.NOp;

            int sortBase = ctx.AllocTemp(nOrderBy + nCols);

            for (int k = 0; k < nCols; k++)
                b.AddOp3(Opcode.Column, outCsr, k, sortBase + nOrderBy + k);

            ordering.EmitKeys(b, sortBase, sortBase + nOrderBy);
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
            b.SetColName(i, 0, outputNames[i]);
    }

    private static int[]? SetOperationCollations(
        Select rightmost, List<(Select Sel, CompoundOp Op)> branches, int columnCount, DatabaseSchema schema)
    {
        if (branches.Skip(1).All(branch => branch.Op == CompoundOp.UnionAll))
            return null;
        int[]? codes = null;
        for (int i = 0; i < columnCount; i++)
        {
            int code = DistinctKeyEmission.CollationCode(ResultCollations.ColumnCollation(rightmost, i, schema, null));
            if (code != VdbeOpFlags.DistinctKeyBinary)
                (codes ??= new int[columnCount])[i] = code;
        }

        return codes;
    }

    private static List<string> OutputNames(Select first, List<CteDefinition>? ctes, DatabaseSchema schema)
    {
        if (PhysicalSelectCompiler.HasStarColumn(first.Columns))
        {
            var single = new Select { Columns = first.Columns, From = first.From, Ctes = first.Ctes ?? ctes };
            if (DerivedTableColumns.OutputNames(single, schema, ctes) is { } expanded)
                return expanded;
        }

        return first.Columns.ConvertAll(static column => StatementSerializer.ResultName(column));
    }

    private static void EnsureSameColumnCounts(List<(Select Sel, CompoundOp Op)> branches, List<CteDefinition>? ctes, DatabaseSchema schema)
    {
        int previous = BranchColumnCount(branches[0].Sel, ctes, schema);
        for (int i = 1; i < branches.Count; i++)
        {
            int current = BranchColumnCount(branches[i].Sel, ctes, schema);
            if (previous >= 0 && current >= 0 && previous != current)
                throw new SatsaviException(
                    $"SELECTs to the left and right of {CompoundOpName(branches[i].Op)} do not have the same number of result columns");
            previous = current;
        }
    }

    private static int BranchColumnCount(Select branch, List<CteDefinition>? ctes, DatabaseSchema schema)
    {
        bool hasStar = false;
        foreach (var column in branch.Columns)
            hasStar |= column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;
        if (!hasStar)
            return branch.Columns.Count;
        var single = new Select { Columns = branch.Columns, From = branch.From, Ctes = branch.Ctes ?? ctes };
        return DerivedTableColumns.OutputNames(single, schema, ctes)?.Count ?? -1;
    }

    private static string CompoundOpName(CompoundOp op) => op switch
    {
        CompoundOp.UnionAll => "UNION ALL",
        CompoundOp.Intersect => "INTERSECT",
        CompoundOp.Except => "EXCEPT",
        _ => "UNION",
    };

    private static void CompileStreamingUnion(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        List<string> outputNames,
        Expr? limitExpr,
        Expr? offsetExpr)
    {
        int nCols = outputNames.Count;
        int limitReg = -1, offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(offsetExpr, offsetReg, ctx);
        }

        int haltLabel = b.MakeLabel();
        int baseReg = ctx.AllocTemp(nCols);
        const int streamCsr = 0;

        var rightmost = branches[^1].Sel;
        bool readsOnDemand = PhysicalSelectCompiler.ReadsRecursion(rightmost);
        var savedLimit  = rightmost.Limit;
        var savedOffset = rightmost.Offset;
        rightmost.Limit  = null;
        rightmost.Offset = null;

        for (int branchIdx = 0; branchIdx < branches.Count; branchIdx++)
        {
            b.AddOp2(Opcode.OpenEphemeral, streamCsr, nCols);
            EmitBranchEval(b, ctx, streamCsr, readsOnDemand ? VdbeExecutor.SubqueryRowsOnDemand : 0, branches[branchIdx].Sel,
                rightmost.Ctes);

            int nextBranchLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, streamCsr, nextBranchLabel);
            int loopTop = b.Vdbe.NOp;

            if (offsetReg >= 0)
            {
                int skipToNext = b.MakeLabel();
                int dontSkip = b.MakeLabel();

                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipToNext);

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

        rightmost.Limit  = savedLimit;
        rightmost.Offset = savedOffset;

        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);

        for (int i = 0; i < nCols; i++)
            b.SetColName(i, 0, outputNames[i]);
    }

    private static bool TryCompileRowidRangeUnionAll(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        DatabaseSchema schema,
        int nCols,
        Expr? limitExpr,
        Expr? offsetExpr)
    {
        if (nCols != 1 || branches.Count == 0 || branches.Skip(1).Any(br => br.Op != CompoundOp.UnionAll))
            return false;

        var plans = new List<RowidUnionBranchPlan>(branches.Count);
        for (int i = 0; i < branches.Count; i++)
        {
            if (!TryGetRowidUnionBranchPlan(branches[i].Sel, schema, out var plan))
                return false;
            plans.Add(plan);
        }

        int limitReg = -1;
        int offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(offsetExpr, offsetReg, ctx);
        }

        int haltLabel = b.MakeLabel();
        b.AllocCursor(plans.Count);

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            int cursor = i;
            int rootPage = plan.Table.RootPage > 0 ? plan.Table.RootPage : 1;
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, rootPage, plan.Table);

            int branchEnd = b.MakeLabel();
            if (plan.LowerValue.HasValue)
            {
                int lowerReg = ctx.AllocTemp();
                if (plan.LowerValue.Value >= int.MinValue && plan.LowerValue.Value <= int.MaxValue)
                    b.AddOp2(Opcode.Integer, (int)plan.LowerValue.Value, lowerReg);
                else
                    b.AddOp4(Opcode.Int64, 0, lowerReg, 0, new P4Union { I64 = plan.LowerValue.Value }, P4Type.Int64);
                b.AddOp4Int(plan.LowerInclusive ? Opcode.SeekGE : Opcode.SeekGT, cursor, branchEnd, lowerReg, 1);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, cursor, branchEnd);
            }

            int loopTop = b.Vdbe.NOp;
            if (offsetReg >= 0)
            {
                int emitLabel = b.MakeLabel();
                int advanceLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, emitLabel);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Next, cursor, advanceLabel);
                b.AddOp2(Opcode.Goto, 0, branchEnd);
                b.ResolveLabel(advanceLabel);
                b.AddOp2(Opcode.Goto, 0, loopTop);
                b.ResolveLabel(emitLabel);
            }

            int rangeResultAddr = plan.UpperValue.HasValue
                ? b.AddOp4(Opcode.RowidRangeResult, cursor, branchEnd, 0,
                    new P4Union { I64 = plan.UpperValue.Value }, P4Type.Int64)
                : b.AddOp4(Opcode.RowidRangeResult, cursor, branchEnd, 0,
                    new P4Union { I64 = 0 }, P4Type.Int64);
            b.Vdbe.AOp[rangeResultAddr].P5 = (byte)(
                (plan.UpperValue.HasValue ? 0x02 : 0) |
                (plan.UpperInclusive ? 0x01 : 0));

            if (limitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, limitReg, haltLabel);
            b.AddOp2(Opcode.Goto, 0, loopTop);
            b.ResolveLabel(branchEnd);
        }

        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        var firstColumn = branches[0].Sel.Columns[0];
        b.SetColName(0, 0, StatementSerializer.ResultName(firstColumn));
        return true;
    }

    private static bool TryCompileSingleColumnDirectUnionDistinct(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        DatabaseSchema schema,
        int nCols,
        Expr? limitExpr,
        Expr? offsetExpr)
    {
        if (nCols != 1 || limitExpr != null || offsetExpr != null)
            return false;

        var plans = new List<DistinctUnionBranchPlan>(branches.Count);
        for (int i = 0; i < branches.Count; i++)
        {
            if (!TryGetDistinctUnionBranchPlan(branches[i].Sel, schema, out var plan))
                return false;
            plans.Add(plan);
        }

        int haltLabel = b.MakeLabel();
        int setReg = ctx.AllocTemp();
        int valueReg = ctx.AllocTemp();
        int rowidReg = ctx.AllocTemp();

        b.AllocCursor(plans.Count);

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            int cursor = i;
            if (!plan.OutputIsRowid &&
                FindLeadingColumnIndex(schema, plan.RowidPlan.Table, plan.OutputColumnIndex) is { } outputIndex)
            {
                EmitDistinctUnionIndexBranch(b, ctx, plan, outputIndex, cursor, setReg, valueReg, rowidReg);
            }
            else
            {
                EmitDistinctUnionTableBranch(b, ctx, plan, cursor, setReg, valueReg, rowidReg);
            }
        }

        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        var firstColumn = branches[0].Sel.Columns[0];
        b.SetColName(0, 0, StatementSerializer.ResultName(firstColumn));
        return true;
    }

    private static void EmitDistinctUnionTableBranch(
        VdbeBuilder b,
        CompileContext ctx,
        DistinctUnionBranchPlan plan,
        int cursor,
        int setReg,
        int valueReg,
        int rowidReg)
    {
        int rootPage = plan.RowidPlan.Table.RootPage > 0 ? plan.RowidPlan.Table.RootPage : 1;
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, rootPage, plan.RowidPlan.Table);

        int branchEnd = b.MakeLabel();
        if (plan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, plan.RowidPlan.LowerValue.Value);
            b.AddOp4Int(plan.RowidPlan.LowerInclusive ? Opcode.SeekGE : Opcode.SeekGT, cursor, branchEnd, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursor, branchEnd);
        }

        int loopTop = b.Vdbe.NOp;
        bool needsRowid = plan.RowidPlan.UpperValue.HasValue || plan.OutputIsRowid;
        if (needsRowid)
            b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        if (plan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, plan.RowidPlan.UpperValue.Value);
            var stopOp = plan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            ExprCompiler.EmitRowidStop(b, stopOp, rowidReg, branchEnd, upperReg);
        }

        int emitReg;
        if (plan.OutputIsRowid)
        {
            emitReg = rowidReg;
        }
        else
        {
            b.AddOp3(Opcode.FastColumn, cursor, plan.OutputColumnIndex, valueReg);
            emitReg = valueReg;
        }

        int duplicateLabel = b.MakeLabel();
        b.AddOp3(Opcode.IntSetTest, setReg, duplicateLabel, emitReg);
        b.AddOp2(Opcode.ResultRow, emitReg, 1);
        b.ResolveLabel(duplicateLabel);

        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(branchEnd);
    }

    private static void EmitDistinctUnionIndexBranch(
        VdbeBuilder b,
        CompileContext ctx,
        DistinctUnionBranchPlan plan,
        IndexInfo index,
        int cursor,
        int setReg,
        int valueReg,
        int rowidReg)
    {
        b.AddOp4Str(Opcode.OpenIndex, cursor, 0, 0, index.Name);

        int branchEnd = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, branchEnd);

        int topLabel = b.Vdbe.NOp;
        b.AddOp3(Opcode.Column, cursor, 0, valueReg);

        int nextValue = b.MakeLabel();
        int nextEntry = b.MakeLabel();
        int emitLabel = b.MakeLabel();

        int valueLoop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, cursor, nextValue, valueReg, 1);
        b.AddOp2(Opcode.IdxRowid, cursor, rowidReg);

        if (plan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, plan.RowidPlan.LowerValue.Value);
            var skipLowerOp = plan.RowidPlan.LowerInclusive ? Opcode.Lt : Opcode.Le;
            b.AddOp3(skipLowerOp, rowidReg, nextEntry, lowerReg);
        }
        if (plan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, plan.RowidPlan.UpperValue.Value);
            var skipUpperOp = plan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(skipUpperOp, rowidReg, nextEntry, upperReg);
        }

        b.AddOp2(Opcode.Goto, 0, emitLabel);

        b.ResolveLabel(nextEntry);
        b.AddOp2(Opcode.Next, cursor, valueLoop);
        b.AddOp2(Opcode.Goto, 0, branchEnd);

        b.ResolveLabel(emitLabel);
        int duplicateLabel = b.MakeLabel();
        b.AddOp3(Opcode.IntSetTest, setReg, duplicateLabel, valueReg);
        b.AddOp2(Opcode.ResultRow, valueReg, 1);
        b.ResolveLabel(duplicateLabel);

        b.ResolveLabel(nextValue);
        b.AddOp4Int(Opcode.SeekGT, cursor, branchEnd, valueReg, 1);
        b.AddOp2(Opcode.Goto, 0, topLabel);
        b.ResolveLabel(branchEnd);
    }

    private static bool TryGetDistinctUnionBranchPlan(Select sel, DatabaseSchema schema, out DistinctUnionBranchPlan plan)
    {
        plan = default;
        if (sel.Distinct ||
            sel.Columns.Count != 1 ||
            sel.From.Count != 1 ||
            sel.GroupBy != null ||
            sel.Having != null ||
            sel.OrderBy != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.Ctes != null ||
            sel.WindowDefs != null)
        {
            return false;
        }

        var from = sel.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None)
        {
            return false;
        }

        var table = schema.FindTable(from.TableName, from.SchemaName ?? "main");
        if (table == null || table.WithoutRowid || table.RootPage <= 0)
            return false;

        var expr = sel.Columns[0].Expression;
        if (expr?.Kind != ExprKind.Column || expr.Name == null)
            return false;

        var projectedColumn = table.FindColumn(expr.Name);
        if (projectedColumn == null || !IsIntegerLikeColumn(projectedColumn))
            return false;

        var rowidPlan = new RowidUnionBranchPlan { Table = table, Alias = from.Alias ?? from.TableName };
        if (!TryApplyRowidRange(sel.Where, table, rowidPlan.Alias, ref rowidPlan))
            return false;

        plan = new DistinctUnionBranchPlan
        {
            RowidPlan = rowidPlan,
            OutputColumnIndex = projectedColumn.Index,
            OutputIsRowid = QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumn)
        };
        return true;
    }

    private static bool TryCompileSingleColumnIndexProbeIntersect(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        DatabaseSchema schema,
        int nCols,
        Expr? limitExpr,
        Expr? offsetExpr)
    {
        if (nCols != 1 || limitExpr != null || offsetExpr != null)
            return false;

        if (!TryGetDistinctUnionBranchPlan(branches[0].Sel, schema, out var leftPlan) ||
            !TryGetDistinctUnionBranchPlan(branches[1].Sel, schema, out var rightPlan) ||
            leftPlan.OutputIsRowid ||
            !rightPlan.OutputIsRowid)
        {
            return false;
        }

        var probeIndex = FindLeadingColumnIndex(schema, leftPlan.RowidPlan.Table, leftPlan.OutputColumnIndex);
        if (probeIndex == null)
            return false;

        int rightCursor = 0;
        int leftIndexCursor = 1;
        int emittedSetReg = ctx.AllocTemp();
        int keyReg = ctx.AllocTemp();
        int leftRowidReg = ctx.AllocTemp();

        b.AllocCursor(2);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, rightCursor, rightPlan.RowidPlan.Table.RootPage, rightPlan.RowidPlan.Table);
        b.AddOp4Str(Opcode.OpenIndex, leftIndexCursor, 0, 0, probeIndex.Name);

        int branchEnd = b.MakeLabel();
        if (rightPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, rightPlan.RowidPlan.LowerValue.Value);
            b.AddOp4Int(rightPlan.RowidPlan.LowerInclusive ? Opcode.SeekGE : Opcode.SeekGT, rightCursor, branchEnd, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, rightCursor, branchEnd);
        }

        int loopTop = b.Vdbe.NOp;
        b.AddOp2(Opcode.Rowid, rightCursor, keyReg);
        if (rightPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, rightPlan.RowidPlan.UpperValue.Value);
            var stopOp = rightPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(stopOp, keyReg, branchEnd, upperReg);
        }

        int duplicateLabel = b.MakeLabel();
        b.AddOp3(Opcode.IntSetTest, emittedSetReg, duplicateLabel, keyReg);

        int nextRight = b.MakeLabel();
        b.AddOp4Int(Opcode.SeekGE, leftIndexCursor, nextRight, keyReg, 1);
        int probeLoopTop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, leftIndexCursor, nextRight, keyReg, 1);
        b.AddOp2(Opcode.IdxRowid, leftIndexCursor, leftRowidReg);
        if (leftPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, leftPlan.RowidPlan.LowerValue.Value);
            var skipLowerOp = leftPlan.RowidPlan.LowerInclusive ? Opcode.Lt : Opcode.Le;
            b.AddOp3(skipLowerOp, leftRowidReg, duplicateLabel, lowerReg);
        }
        if (leftPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, leftPlan.RowidPlan.UpperValue.Value);
            var skipUpperOp = leftPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(skipUpperOp, leftRowidReg, duplicateLabel, upperReg);
        }

        b.AddOp2(Opcode.ResultRow, keyReg, 1);
        b.AddOp2(Opcode.Goto, 0, nextRight);

        b.ResolveLabel(duplicateLabel);
        b.AddOp2(Opcode.Next, leftIndexCursor, probeLoopTop);
        b.ResolveLabel(nextRight);
        b.AddOp2(Opcode.Next, rightCursor, loopTop);
        b.ResolveLabel(branchEnd);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        var firstColumn = branches[0].Sel.Columns[0];
        b.SetColName(0, 0, StatementSerializer.ResultName(firstColumn));
        return true;
    }

    private static bool TryCompileSingleColumnIndexProbeExcept(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        DatabaseSchema schema,
        int nCols,
        Expr? limitExpr,
        Expr? offsetExpr)
    {
        if (nCols != 1 || limitExpr != null || offsetExpr != null)
            return false;

        if (!TryGetDistinctUnionBranchPlan(branches[0].Sel, schema, out var leftPlan) ||
            !TryGetDistinctUnionBranchPlan(branches[1].Sel, schema, out var rightPlan) ||
            leftPlan.OutputIsRowid ||
            !rightPlan.OutputIsRowid)
        {
            return false;
        }

        var leftIndex = FindLeadingColumnIndex(schema, leftPlan.RowidPlan.Table, leftPlan.OutputColumnIndex);
        if (leftIndex == null)
        {
            if (leftPlan.RowidPlan.LowerValue.HasValue ||
                leftPlan.RowidPlan.UpperValue.HasValue)
            {
                CompileBoundedTableScanExcept(branches, b, ctx, leftPlan, rightPlan);
                return true;
            }
            return false;
        }

        int leftIndexCursor = 0;
        int rightCursor = 1;
        int keyReg = ctx.AllocTemp();
        int leftRowidReg = ctx.AllocTemp();

        b.AllocCursor(2);
        b.AddOp4Str(Opcode.OpenIndex, leftIndexCursor, 0, 0, leftIndex.Name);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, rightCursor, rightPlan.RowidPlan.Table.RootPage, rightPlan.RowidPlan.Table);

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, leftIndexCursor, endLabel);

        int topLabel = b.Vdbe.NOp;
        b.AddOp3(Opcode.Column, leftIndexCursor, 0, keyReg);

        int nextCategory = b.MakeLabel();
        int nextEntry = b.MakeLabel();
        int emitLabel = b.MakeLabel();

        int categoryLoop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, leftIndexCursor, nextCategory, keyReg, 1);
        b.AddOp2(Opcode.IdxRowid, leftIndexCursor, leftRowidReg);

        if (leftPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, leftPlan.RowidPlan.LowerValue.Value);
            var skipLowerOp = leftPlan.RowidPlan.LowerInclusive ? Opcode.Lt : Opcode.Le;
            b.AddOp3(skipLowerOp, leftRowidReg, nextEntry, lowerReg);
        }
        if (leftPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, leftPlan.RowidPlan.UpperValue.Value);
            var skipUpperOp = leftPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(skipUpperOp, leftRowidReg, nextEntry, upperReg);
        }

        if (rightPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, rightPlan.RowidPlan.LowerValue.Value);
            var outsideLowerOp = rightPlan.RowidPlan.LowerInclusive ? Opcode.Lt : Opcode.Le;
            b.AddOp3(outsideLowerOp, keyReg, emitLabel, lowerReg);
        }
        if (rightPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, rightPlan.RowidPlan.UpperValue.Value);
            var outsideUpperOp = rightPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(outsideUpperOp, keyReg, emitLabel, upperReg);
        }

        b.AddOp3(Opcode.NotExists, rightCursor, emitLabel, keyReg);
        b.AddOp2(Opcode.Goto, 0, nextCategory);

        b.ResolveLabel(emitLabel);
        b.AddOp2(Opcode.ResultRow, keyReg, 1);
        b.AddOp2(Opcode.Goto, 0, nextCategory);

        b.ResolveLabel(nextEntry);
        b.AddOp2(Opcode.Next, leftIndexCursor, categoryLoop);
        b.AddOp2(Opcode.Goto, 0, endLabel);

        b.ResolveLabel(nextCategory);
        b.AddOp4Int(Opcode.SeekGT, leftIndexCursor, endLabel, keyReg, 1);
        b.AddOp2(Opcode.Goto, 0, topLabel);

        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        var firstColumn = branches[0].Sel.Columns[0];
        b.SetColName(0, 0, StatementSerializer.ResultName(firstColumn));
        return true;
    }

    private static void CompileBoundedTableScanExcept(
        List<(Select Sel, CompoundOp Op)> branches,
        VdbeBuilder b,
        CompileContext ctx,
        DistinctUnionBranchPlan leftPlan,
        DistinctUnionBranchPlan rightPlan)
    {
        const int leftCursor = 0;
        const int rightCursor = 1;
        int seenSetReg = ctx.AllocTemp();
        int keyReg = ctx.AllocTemp();
        int leftRowidReg = ctx.AllocTemp();

        b.AllocCursor(2);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, leftCursor, leftPlan.RowidPlan.Table.RootPage, leftPlan.RowidPlan.Table);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, rightCursor, rightPlan.RowidPlan.Table.RootPage, rightPlan.RowidPlan.Table);

        int endLabel = b.MakeLabel();
        if (leftPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, leftPlan.RowidPlan.LowerValue.Value);
            b.AddOp4Int(leftPlan.RowidPlan.LowerInclusive ? Opcode.SeekGE : Opcode.SeekGT,
                leftCursor, endLabel, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, leftCursor, endLabel);
        }

        int loopTop = b.Vdbe.NOp;
        b.AddOp2(Opcode.Rowid, leftCursor, leftRowidReg);
        if (leftPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, leftPlan.RowidPlan.UpperValue.Value);
            var stopOp = leftPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            ExprCompiler.EmitRowidStop(b, stopOp, leftRowidReg, endLabel, upperReg);
        }

        b.AddOp3(Opcode.FastColumn, leftCursor, leftPlan.OutputColumnIndex, keyReg);
        int nextLeft = b.MakeLabel();
        b.AddOp3(Opcode.IntSetTest, seenSetReg, nextLeft, keyReg);
        int emitLabel = b.MakeLabel();

        if (rightPlan.RowidPlan.LowerValue.HasValue)
        {
            int lowerReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, lowerReg, rightPlan.RowidPlan.LowerValue.Value);
            var outsideLowerOp = rightPlan.RowidPlan.LowerInclusive ? Opcode.Lt : Opcode.Le;
            b.AddOp3(outsideLowerOp, keyReg, emitLabel, lowerReg);
        }
        if (rightPlan.RowidPlan.UpperValue.HasValue)
        {
            int upperReg = ctx.AllocTemp();
            EmitIntegerLiteral(b, upperReg, rightPlan.RowidPlan.UpperValue.Value);
            var outsideUpperOp = rightPlan.RowidPlan.UpperInclusive ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(outsideUpperOp, keyReg, emitLabel, upperReg);
        }

        b.AddOp3(Opcode.NotExists, rightCursor, emitLabel, keyReg);
        b.AddOp2(Opcode.Goto, 0, nextLeft);

        b.ResolveLabel(emitLabel);
        b.AddOp2(Opcode.ResultRow, keyReg, 1);
        b.ResolveLabel(nextLeft);
        b.AddOp2(Opcode.Next, leftCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        var firstColumn = branches[0].Sel.Columns[0];
        b.SetColName(0, 0,
            StatementSerializer.ResultName(firstColumn));
    }

    private static IndexInfo? FindLeadingColumnIndex(DatabaseSchema schema, TableInfo table, int columnIndex)
    {
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
            if (index.WhereExpr != null ||
                index.Descending.Count > 0 && index.Descending[0] ||
                index.ColumnIndexes.Count == 0 ||
                index.ColumnIndexes[0] != columnIndex)
            {
                continue;
            }

            return index;
        }

        return null;
    }

    private static bool TryGetRowidUnionBranchPlan(Select sel, DatabaseSchema schema, out RowidUnionBranchPlan plan)
    {
        plan = default;
        if (sel.Distinct ||
            sel.Columns.Count != 1 ||
            sel.From.Count != 1 ||
            sel.GroupBy != null ||
            sel.Having != null ||
            sel.OrderBy != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.Ctes != null ||
            sel.WindowDefs != null)
        {
            return false;
        }

        var from = sel.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None)
        {
            return false;
        }

        var table = schema.FindTable(from.TableName, from.SchemaName ?? "main");
        if (table == null || table.WithoutRowid || table.RootPage <= 0)
            return false;

        var expr = sel.Columns[0].Expression;
        if (expr?.Kind != ExprKind.Column || expr.Name == null)
            return false;

        var projectedColumn = table.FindColumn(expr.Name);
        if (projectedColumn == null || !QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumn))
            return false;

        plan = new RowidUnionBranchPlan { Table = table, Alias = from.Alias ?? from.TableName };
        return TryApplyRowidRange(sel.Where, table, plan.Alias, ref plan);
    }

    private static bool TryApplyRowidRange(Expr? where, TableInfo table, string? alias, ref RowidUnionBranchPlan plan)
    {
        if (where == null)
            return true;

        if (where.Kind == ExprKind.Binary &&
            SqlIdentifier.Equals(where.Name, "AND") &&
            where.Args?.Count == 2)
        {
            return TryApplyRowidRange(where.Args[0], table, alias, ref plan) &&
                   TryApplyRowidRange(where.Args[1], table, alias, ref plan);
        }

        if (where.Kind != ExprKind.Binary || where.Args?.Count != 2)
            return false;

        if (TryApplyRowidBound(where.Args[0], where.Args[1], where.Name ?? "", table, alias, ref plan))
            return true;
        return TryApplyRowidBound(where.Args[1], where.Args[0], FlipRangeOp(where.Name ?? ""), table, alias, ref plan);
    }

    private static bool TryApplyRowidBound(
        Expr lhs,
        Expr rhs,
        string op,
        TableInfo table,
        string? alias,
        ref RowidUnionBranchPlan plan)
    {
        if (lhs.Kind != ExprKind.Column ||
            lhs.Name == null ||
            rhs.Kind != ExprKind.Lit_Int ||
            !IsBranchRowidColumn(lhs, table, alias))
        {
            return false;
        }

        long value = rhs.IntVal;
        switch (op)
        {
            case ">":
            case ">=":
                if (!plan.LowerValue.HasValue ||
                    value > plan.LowerValue.Value ||
                    (value == plan.LowerValue.Value && op == ">"))
                {
                    plan.LowerValue = value;
                    plan.LowerInclusive = op == ">=";
                }
                return true;

            case "<":
            case "<=":
                if (value > int.MaxValue || value < int.MinValue)
                    return false;
                if (!plan.UpperValue.HasValue ||
                    value < plan.UpperValue.Value ||
                    (value == plan.UpperValue.Value && op == "<"))
                {
                    plan.UpperValue = value;
                    plan.UpperInclusive = op == "<=";
                }
                return true;

            case "=":
            case "==":
                plan.LowerValue = value;
                plan.LowerInclusive = true;
                plan.UpperValue = value;
                plan.UpperInclusive = true;
                return value <= int.MaxValue && value >= int.MinValue;

            default:
                return false;
        }
    }

    private static bool IsBranchRowidColumn(Expr expr, TableInfo table, string? alias)
    {
        if (expr.TableName != null &&
            !SqlIdentifier.Equals(expr.TableName, alias) &&
            !SqlIdentifier.Equals(expr.TableName, table.Name))
        {
            return false;
        }

        var column = table.FindColumn(expr.Name ?? "");
        return column != null && QueryPlanningHelpers.IsIntegerPrimaryKey(column);
    }

    private static string FlipRangeOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op,
    };

    private static bool IsIntegerLikeColumn(ColumnInfo column)
    {
        if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            return true;

        return column.TypeName != null &&
               column.TypeName.StartsWith("INT", StringComparison.OrdinalIgnoreCase);
    }

    private static void EmitIntegerLiteral(VdbeBuilder b, int destReg, long value)
    {
        if (value >= int.MinValue && value <= int.MaxValue)
            b.AddOp2(Opcode.Integer, (int)value, destReg);
        else
            b.AddOp4(Opcode.Int64, 0, destReg, 0, new P4Union { I64 = value }, P4Type.Int64);
    }

    private struct DistinctUnionBranchPlan
    {
        public RowidUnionBranchPlan RowidPlan;
        public int OutputColumnIndex;
        public bool OutputIsRowid;
    }

    private struct RowidUnionBranchPlan
    {
        public TableInfo Table;
        public string? Alias;
        public long? LowerValue;
        public bool LowerInclusive;
        public long? UpperValue;
        public bool UpperInclusive;
    }



    private static void EmitBranchEval(
        VdbeBuilder b,
        CompileContext ctx,
        int cursor,
        int mode,
        Select branch,
        List<CteDefinition>? ctes)
    {
        string sql = CorrelatedSubqueryBinder.Serialize(
            branch,
            ctx,
            select => StatementSerializer.SelectBranchToSql(select, ctes),
            includePrior: false,
            out var arguments);
        int argBase = 0;
        if (arguments.Count > 0)
        {
            argBase = ctx.AllocTemp(arguments.Count);
            for (int i = 0; i < arguments.Count; i++)
                ExprCompiler.Compile(arguments[i], argBase + i, ctx);
        }

        int addr = b.AddOp4Str(Opcode.SubQueryEval, cursor, mode, argBase, sql);
        b.Vdbe.AOp[addr].P5 = (ushort)arguments.Count;
    }
}
