using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    internal static bool HasWindowFunc(Expr? expr)
        => expr != null &&
           (expr.Over != null || HasWindowFunc(expr.LeftExpr) || expr.Args?.Exists(HasWindowFunc) == true);

    private static void CollectWindowFuncExprs(Expr? expr, List<Expr> result)
    {
        if (expr == null)
            return;
        if (expr.Over != null)
        {
            if (!result.Contains(expr))
                result.Add(expr);
            return;
        }

        CollectWindowFuncExprs(expr.LeftExpr, result);
        expr.Args?.ForEach(arg => CollectWindowFuncExprs(arg, result));
    }

    private static bool IsRunningRowsFrame(WindowSpec spec)
        => spec is
        {
            FrameType: WindowFrameType.Rows,
            FrameStart: WindowFrameBound.UnboundedPreceding,
            FrameEnd: WindowFrameBound.CurrentRow,
            Exclusion: WindowFrameExclusion.None,
        };

    private static string SumAccumulatorFunction(string fn) => fn == "SUM" ? "sum" : "total";

    private static void EmitSumAccumulatorStep(int accumulatorReg, int argReg, int resultReg, string fn, VdbeBuilder b)
    {
        string function = SumAccumulatorFunction(fn);
        b.AddOp4Str(Opcode.AggStep, 1, argReg, accumulatorReg, function);
        b.AddOp4Str(Opcode.AggValue, accumulatorReg, resultReg, 0, function);
    }
}
