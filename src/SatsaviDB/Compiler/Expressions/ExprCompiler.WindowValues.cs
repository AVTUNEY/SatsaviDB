using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    private static bool TryCompileWindowValueFunction(Expr expr, int targetReg, CompileContext ctx)
    {
        if (ctx.WindowRowReg < 0 || ctx.WindowSorterCur < 0)
            return false;

        string name = expr.Name ?? "";
        if ((name.Equals("LAG", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("LEAD", StringComparison.OrdinalIgnoreCase)) &&
            ctx.WindowLagLeadSorterCols?.TryGetValue(expr, out int lagLeadColumn) == true)
        {
            CompileLagLead(expr, name.Equals("LEAD", StringComparison.OrdinalIgnoreCase), lagLeadColumn, targetReg, ctx);
            return true;
        }

        if (ctx.WindowValueFrames == null || !ctx.WindowValueFrames.TryGetValue(expr, out var frame) ||
            ctx.WindowFirstLastNthSorterCols?.TryGetValue(expr, out int valueColumn) != true)
            return false;

        var b = ctx.Builder;
        int idxReg = ctx.AllocTemp();
        int empty = b.MakeLabel();
        int done = b.MakeLabel();
        if (name.Equals("FIRST_VALUE", StringComparison.OrdinalIgnoreCase))
        {
            b.AddOp2(Opcode.SCopy, frame.Start, idxReg);
        }
        else if (name.Equals("LAST_VALUE", StringComparison.OrdinalIgnoreCase))
        {
            b.AddOp2(Opcode.SCopy, frame.End, idxReg);
        }
        else
        {
            int nReg = ctx.AllocTemp();
            Compile(expr.Args![1], nReg, ctx);
            int valid = b.MakeLabel();
            int invalid = b.AddOp2(Opcode.MustBeInt, nReg, 0);
            b.AddOp2(Opcode.IfPos, nReg, valid);
            b.JumpHere(invalid);
            b.AddOp4Str(Opcode.Halt, (int)ResultCode.Error, 0, 0,
                "second argument to nth_value must be a positive integer");
            b.ResolveLabel(valid);
            b.AddOp3(Opcode.Add, frame.Start, nReg, idxReg);
            b.AddOp2(Opcode.AddImm, idxReg, -1);
        }

        b.AddOp3(Opcode.Gt, frame.Start, empty, frame.End);
        b.AddOp3(Opcode.Lt, idxReg, empty, frame.Start);
        b.AddOp3(Opcode.Gt, idxReg, empty, frame.End);
        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, valueColumn);
        b.AddOp2(Opcode.Goto, 0, done);
        b.ResolveLabel(empty);
        b.AddOp2(Opcode.Null, 0, targetReg);
        b.ResolveLabel(done);
        return true;
    }

    private static void CompileLagLead(Expr expr, bool lead, int column, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        int offsetReg = ctx.AllocTemp();
        int idxReg = ctx.AllocTemp();
        int missing = b.MakeLabel();
        int done = b.MakeLabel();
        if (expr.Args is { Count: >= 2 })
            Compile(expr.Args[1], offsetReg, ctx);
        else
            b.AddOp2(Opcode.Integer, 1, offsetReg);
        b.AddOp2(Opcode.IsNull, offsetReg, missing);
        if (lead)
            b.AddOp3(Opcode.Add, ctx.WindowRowReg, offsetReg, idxReg);
        else
            b.AddOp3(Opcode.Subtract, ctx.WindowRowReg, offsetReg, idxReg);
        b.AddOp3(Opcode.Lt, idxReg, missing, ctx.WindowPartStartReg);
        b.AddOp3(Opcode.Gt, idxReg, missing, ctx.WindowPartLastReg);
        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, column);
        b.AddOp2(Opcode.Goto, 0, done);
        b.ResolveLabel(missing);
        if (expr.Args is { Count: >= 3 })
            Compile(expr.Args[2], targetReg, ctx);
        else
            b.AddOp2(Opcode.Null, 0, targetReg);
        b.ResolveLabel(done);
    }
}
