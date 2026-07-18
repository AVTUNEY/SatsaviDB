using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private readonly struct LimitState
    {
        public readonly int LimitReg;
        public readonly int OffsetReg;

        public LimitState(int limitReg, int offsetReg)
        {
            LimitReg = limitReg;
            OffsetReg = offsetReg;
        }

        public bool HasLimit => LimitReg >= 0;
        public bool HasOffset => OffsetReg >= 0;
    }

    private static LimitState EmitLimitSetup(
        Select select,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel)
    {
        if (select.Limit == null)
            return new LimitState(-1, -1);

        int limitReg = ctx.AllocTemp();
        ExprCompiler.Compile(select.Limit, limitReg, ctx);
        b.AddOp2(Opcode.IfNot, limitReg, endLabel);

        int offsetReg = -1;
        if (select.Offset != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Offset, offsetReg, ctx);
        }

        return new LimitState(limitReg, offsetReg);
    }

    private static void EmitLimitBeforeRow(LimitState limit, SortState sort, VdbeBuilder b, int skipRowLabel)
    {
        if (sort.HasSort)
            return;

        if (limit.HasOffset)
            b.AddOp3(Opcode.IfPos, limit.OffsetReg, skipRowLabel, 1);
    }

    private static void EmitLimitAfterRow(LimitState limit, SortState sort, VdbeBuilder b, int endLabel)
    {
        if (sort.HasSort)
            return;

        if (limit.HasLimit)
            b.AddOp2(Opcode.DecrJumpZero, limit.LimitReg, endLabel);
    }
}
