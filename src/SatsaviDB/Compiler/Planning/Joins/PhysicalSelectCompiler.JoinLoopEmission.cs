using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private enum InnerJoinLoopKind
    {
        Scan,
        RowidProbe,
        IndexProbe,
        HashProbe,
    }

    private sealed class InnerJoinLoopInputs
    {
        public Expr?[] JoinOnConds = [];
        public int[] MatchedRegs = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public bool[]? IndexProbeRowidOnly;
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public IndexInfo?[] InnerIndexInfo = [];
        public TableInfo?[] InnerTableInfo = [];
        public bool[]? InnerIndexCoversJoinBody;
        public (Expr InnerKey, Expr OuterKey)?[]? HashJoinKey;
        public int[]? HashJoinHtId;
        public int[]? HashJoinMatchReg;
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)>? TvfJoinInfo;
        public Dictionary<int, (TableInfo ti, string? alias)>? RTreeCursors;
        public Expr? RTreeWhere;
        public Func<int, IEnumerable<Expr?>>? CoveredCacheExpressions;
        public Func<int, bool>? RowidProbeExistsOnly;
    }

    private sealed class InnerJoinLoopFrame
    {
        public InnerJoinLoopFrame(int count)
        {
            Kind = new InnerJoinLoopKind[count];
            TopAddr = new int[count];
            NextLabel = new int[count];
            ContinueLabel = new int[count];
            DoneLabel = new int[count];
            NullModeReg = new int[count];
        }

        public InnerJoinLoopKind[] Kind { get; }
        public int[] TopAddr { get; }
        public int[] NextLabel { get; }
        public int[] ContinueLabel { get; }
        public int[] DoneLabel { get; }
        public int[] NullModeReg { get; }
    }

    private static InnerJoinLoopFrame EmitInnerJoinLoopHeads(
        InnerJoinLoopInputs inputs,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b,
        ref Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var frame = new InnerJoinLoopFrame(cursorMap.Count);
        for (int i = 1; i < cursorMap.Count; i++)
            EmitInnerJoinLoopHead(inputs, frame, i, cursorMap, ctx, b, ref columnRegs);
        return frame;
    }

    private static void EmitInnerJoinLoopHead(
        InnerJoinLoopInputs inputs,
        InnerJoinLoopFrame frame,
        int i,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b,
        ref Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var (cursor, endLabel) = cursorMap[i];
        bool isOuter = inputs.MatchedRegs[i] >= 0;
        frame.NextLabel[i] = b.MakeLabel();
        frame.ContinueLabel[i] = b.MakeLabel();
        frame.DoneLabel[i] = b.MakeLabel();
        frame.NullModeReg[i] = -1;
        int nextLabel = frame.NextLabel[i];

        if (isOuter)
        {
            frame.NullModeReg[i] = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, inputs.MatchedRegs[i]);
            b.AddOp2(Opcode.Integer, 0, frame.NullModeReg[i]);
        }

        var regs = isOuter && columnRegs != null
            ? new Dictionary<(int Cursor, int Column), int>(columnRegs)
            : columnRegs;

        if (inputs.TvfJoinInfo != null && inputs.TvfJoinInfo.TryGetValue(cursor, out var tvf))
        {
            for (int ai = 0; ai < tvf.args.Count; ai++)
                CompileWithOptionalCache(tvf.args[ai], tvf.argReg + ai, ctx, regs);
            if (tvf.args.Count == 0)
                b.AddOp2(Opcode.Null, 0, tvf.argReg);
            b.AddOp4Str(Opcode.TvfOpen, cursor, tvf.argReg, tvf.args.Count, tvf.funcName);
        }

        if (inputs.RTreeCursors != null)
            EmitRTreeFilterIfNeeded(cursor, inputs.RTreeCursors, inputs.RTreeWhere, ctx, b);

        Expr? remainingOn = inputs.JoinOnConds[i];
        if (inputs.RowidProbeExpr[i] != null)
        {
            frame.Kind[i] = InnerJoinLoopKind.RowidProbe;
            int rowidReg = ctx.AllocTemp();
            CompileWithOptionalCache(inputs.RowidProbeExpr[i]!, rowidReg, ctx, regs);
            ExprCompiler.ForgetConvertedColumn(inputs.RowidProbeExpr[i]!, rowidReg, Affinity.Integer, ctx, regs);
            b.AddOp2(Opcode.MustBeInt, rowidReg, endLabel);
            int notExistsOp = b.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);
            b.Vdbe.AOp[notExistsOp].P5 = !isOuter && inputs.RowidProbeExistsOnly != null && inputs.RowidProbeExistsOnly(i)
                ? NotExistsExistsOnly
                : RowidPayloadCacheMode(inputs.InnerTableInfo[i]);
            remainingOn = null;
        }
        else if (inputs.IndexProbe[i] != null)
        {
            frame.Kind[i] = InnerJoinLoopKind.IndexProbe;
            var probe = inputs.IndexProbe[i]!.Value;
            int idxCursor = inputs.IdxProbeCursor[i];
            int keyReg = inputs.IdxProbeKeyReg[i];
            int keyCols = inputs.IdxProbeKeyCols[i];
            CompileIndexProbeKey(probe, keyReg, ctx, regs);
            for (int keyCol = 0; keyCol < keyCols; keyCol++)
                b.AddOp2(Opcode.IsNull, keyReg + keyCol, endLabel);
            b.AddOp4Int(Opcode.SeekGE, idxCursor, endLabel, keyReg, keyCols);
            frame.TopAddr[i] = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, idxCursor, endLabel, keyReg, keyCols);
            EmitInnerIndexProbeRow(inputs, i, cursor, idxCursor, isOuter, nextLabel, ctx, b, ref regs);
            remainingOn = probe.Residual;
        }
        else if (inputs.HashJoinKey?[i] != null)
        {
            frame.Kind[i] = InnerJoinLoopKind.HashProbe;
            int matchReg = ctx.AllocTemp();
            inputs.HashJoinMatchReg![i] = matchReg;
            int probeKeyReg = ctx.AllocTemp();
            CompileWithOptionalCache(inputs.HashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx, regs);
            b.AddOp3(Opcode.ProbeHashTable, inputs.HashJoinHtId![i], probeKeyReg, matchReg);
            b.AddOp2(Opcode.IsNull, matchReg, endLabel);
            frame.TopAddr[i] = b.Vdbe.NOp;
            int notExistsOp = b.AddOp3(Opcode.NotExists, cursor, nextLabel, matchReg);
            b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(inputs.InnerTableInfo[i]);
        }
        else
        {
            frame.Kind[i] = InnerJoinLoopKind.Scan;
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
            frame.TopAddr[i] = b.Vdbe.NOp;
        }

        if (remainingOn != null)
        {
            int condReg = ctx.AllocTemp();
            CompileWithOptionalCache(remainingOn, condReg, ctx, regs);
            b.AddOp2(Opcode.IfNot, condReg, nextLabel);
        }

        if (isOuter)
            b.AddOp2(Opcode.Integer, 1, inputs.MatchedRegs[i]);
        else
            columnRegs = regs;

        b.ResolveLabel(frame.ContinueLabel[i]);
    }

    private static void EmitInnerIndexProbeRow(
        InnerJoinLoopInputs inputs,
        int i,
        int cursor,
        int idxCursor,
        bool isOuter,
        int nextLabel,
        CompileContext ctx,
        VdbeBuilder b,
        ref Dictionary<(int Cursor, int Column), int>? regs)
    {
        var indexInfo = inputs.InnerIndexInfo[i];
        var tableInfo = inputs.InnerTableInfo[i];
        bool canCache = !isOuter && indexInfo != null && tableInfo != null && inputs.CoveredCacheExpressions != null;

        if (canCache && inputs.InnerIndexCoversJoinBody != null && inputs.InnerIndexCoversJoinBody[i])
        {
            var required = CollectReferencedTableColumnsForCache(tableInfo!, cursor, ctx, inputs.CoveredCacheExpressions!(i));
            int coveredRowidReg = -1;
            if (CoveredCacheNeedsRowid(tableInfo!, required))
            {
                coveredRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, idxCursor, coveredRowidReg);
            }
            MergeColumnRegs(ref regs, EmitCoveredIndexColumnCache(indexInfo!, tableInfo!, cursor, idxCursor, coveredRowidReg, ctx, b, required));
            return;
        }

        if (!isOuter && inputs.IndexProbeRowidOnly != null && inputs.IndexProbeRowidOnly[i])
        {
            if (inputs.RowidProbeExistsOnly?.Invoke(i) == true)
                return;
            int alias = tableInfo == null ? -1 : SchemaObjectFactory.RowidAliasColumn(tableInfo);
            if (alias >= 0)
            {
                int keyRegister = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, idxCursor, keyRegister);
                MergeColumnRegs(ref regs, new Dictionary<(int Cursor, int Column), int> { [(cursor, alias)] = keyRegister });
                return;
            }
        }

        int rowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.IdxRowid, idxCursor, rowidReg);
        int notExistsOp = b.AddOp3(Opcode.NotExists, cursor, nextLabel, rowidReg);
        b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(tableInfo, indexInfo);
        if (!canCache)
            return;

        var requiredColumns = CollectReferencedTableColumnsForCache(tableInfo!, cursor, ctx, inputs.CoveredCacheExpressions!(i));
        var partialRegs = EmitCoveredIndexColumnCache(indexInfo!, tableInfo!, cursor, idxCursor, rowidReg, ctx, b, requiredColumns);
        if (partialRegs.Count > 0)
            MergeColumnRegs(ref regs, partialRegs);
    }

    private static void MergeColumnRegs(
        ref Dictionary<(int Cursor, int Column), int>? target,
        Dictionary<(int Cursor, int Column), int> source)
    {
        if (target == null)
        {
            target = source;
            return;
        }
        foreach (var kv in source)
            target[kv.Key] = kv.Value;
    }

    private static void CompileWithOptionalCache(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (columnRegs != null)
            ExprCompiler.CompileWithColumnCache(expr, targetReg, ctx, columnRegs);
        else
            ExprCompiler.Compile(expr, targetReg, ctx);
    }

    private static void EmitInnerJoinLoopTails(
        InnerJoinLoopInputs inputs,
        InnerJoinLoopFrame frame,
        List<(int cursor, int endLabel)> cursorMap,
        VdbeBuilder b)
    {
        for (int i = cursorMap.Count - 1; i >= 1; i--)
        {
            var (cursor, endLabel) = cursorMap[i];
            bool isOuter = inputs.MatchedRegs[i] >= 0;
            b.ResolveLabel(frame.NextLabel[i]);
            if (isOuter)
                b.AddOp2(Opcode.If, frame.NullModeReg[i], frame.DoneLabel[i]);

            switch (frame.Kind[i])
            {
                case InnerJoinLoopKind.Scan:
                    b.AddOp2(Opcode.Next, cursor, frame.TopAddr[i]);
                    break;
                case InnerJoinLoopKind.IndexProbe:
                    b.AddOp2(Opcode.Next, inputs.IdxProbeCursor[i], frame.TopAddr[i]);
                    break;
                case InnerJoinLoopKind.HashProbe:
                    b.AddOp2(Opcode.NextHashMatch, inputs.HashJoinHtId![i], inputs.HashJoinMatchReg![i]);
                    b.AddOp2(Opcode.NotNull, inputs.HashJoinMatchReg[i], frame.TopAddr[i]);
                    break;
            }

            b.ResolveLabel(endLabel);
            if (isOuter)
            {
                b.AddOp2(Opcode.If, inputs.MatchedRegs[i], frame.DoneLabel[i]);
                b.AddOp2(Opcode.NullRow, cursor, 0);
                b.AddOp2(Opcode.Integer, 1, frame.NullModeReg[i]);
                b.AddOp2(Opcode.Goto, 0, frame.ContinueLabel[i]);
            }
            b.ResolveLabel(frame.DoneLabel[i]);
        }
    }
}
