using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private static int EmitIndexScanStart(
        QueryPlan plan, int indexCursor, int endLabel, CompileContext ctx, VdbeBuilder b)
    {
        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        if (plan.Type == QueryPlan.PlanType.IndexEquality)
        {
            int equalityKey = EmitIndexScanKey(plan, prefixCount == 0 ? plan.EqualityTerm : null, endLabel, ctx, b, out int count);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, endLabel, equalityKey, count);
            int equalityTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, indexCursor, endLabel, equalityKey, count);
            return equalityTop;
        }

        (WhereTerm? first, bool includesFirst, WhereTerm? last, bool includesLast) =
            IndexScanBounds.Of(plan, ctx.Schema.FindIndex(plan.IndexName!));

        if (first != null || prefixCount > 0)
        {
            int firstKey = EmitIndexScanKey(plan, first, endLabel, ctx, b, out int count);
            var seek = first != null && !includesFirst ? Opcode.SeekGT : Opcode.SeekGE;
            b.AddOp4Int(seek, indexCursor, endLabel, firstKey, count);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }

        int stopKey = 0;
        int stopCount = 0;
        if (last != null || prefixCount > 0)
            stopKey = EmitIndexScanKey(plan, last, endLabel, ctx, b, out stopCount);
        int top = b.Vdbe.NOp;
        if (stopCount > 0)
        {
            var stop = last != null && !includesLast ? Opcode.IdxGE : Opcode.IdxGT;
            b.AddOp4Int(stop, indexCursor, endLabel, stopKey, stopCount);
        }

        return top;
    }

    private static int EmitIndexScanKey(
        QueryPlan plan, WhereTerm? last, int endLabel, CompileContext ctx, VdbeBuilder b, out int count)
    {
        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        count = prefixCount + (last == null ? 0 : 1);
        int keyReg = ctx.AllocTemp(count);
        for (int i = 0; i < prefixCount; i++)
            ExprCompiler.Compile(plan.IndexPrefixTerms![i].ValueExpr, keyReg + i, ctx);
        if (last != null)
            ExprCompiler.Compile(last.Value.ValueExpr, keyReg + prefixCount, ctx);
        for (int i = 0; i < count; i++)
            b.AddOp2(Opcode.IsNull, keyReg + i, endLabel);
        return keyReg;
    }

    private static void EmitSkipUnlessWhere(Expr? where, int skipLabel, CompileContext ctx, VdbeBuilder b)
    {
        if (where == null)
            return;
        int conditionReg = ctx.AllocTemp();
        ExprCompiler.Compile(where, conditionReg, ctx);
        b.AddOp2(Opcode.IfNot, conditionReg, skipLabel);
    }
}
