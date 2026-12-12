using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    private static bool TryResolveFtsMatch(Expr expr, CompileContext ctx, out TableInfo table, out int cursor,
        out string? column)
    {
        table = null!;
        cursor = -1;
        column = null;
        foreach (var (alias, candidate, candidateCursor) in ctx.Tables)
        {
            if (!FtsMatchTarget.IsMatchTerm(expr, alias, candidate, out column))
                continue;
            table = candidate;
            cursor = candidateCursor;
            return true;
        }

        return false;
    }

    private static bool TryCompileFtsMatch(Expr expr, int targetReg, CompileContext ctx)
    {
        if (!TryResolveFtsMatch(expr, ctx, out var table, out int cursor, out string? column))
            return false;

        var b = ctx.Builder;
        int argsBase = ctx.AllocTemp(3);
        b.AddOp4Str(Opcode.String8, 0, argsBase, 0, table.Name);
        b.AddOp2(Opcode.Rowid, cursor, argsBase + 1);
        Compile(FtsMatchTarget.Query(expr, column), argsBase + 2, ctx);
        b.AddOp4Str(Opcode.Function, 3, argsBase, targetReg, "fts_match");
        return true;
    }

    private static bool TryCompileFtsAuxiliaryFunction(Expr expr, int targetReg, CompileContext ctx)
    {
        string? function = expr.Name switch
        {
            _ when string.Equals(expr.Name, "HIGHLIGHT", StringComparison.OrdinalIgnoreCase) => "fts_highlight",
            _ when string.Equals(expr.Name, "SNIPPET", StringComparison.OrdinalIgnoreCase) => "fts_snippet",
            _ => null,
        };
        if (function == null || expr.Args is not { Count: > 0 } args || args[0].Kind != ExprKind.Column)
            return false;

        TableInfo? table = null;
        int cursor = -1;
        foreach (var (alias, candidate, candidateCursor) in ctx.Tables)
        {
            if (FtsMatchTarget.Resolves(args[0], alias, candidate, out string? column) && column == null)
            {
                table = candidate;
                cursor = candidateCursor;
                break;
            }
        }

        if (table == null)
            return false;

        var b = ctx.Builder;
        int argsBase = ctx.AllocTemp(args.Count + 1);
        b.AddOp4Str(Opcode.String8, 0, argsBase, 0, table.Name);
        b.AddOp2(Opcode.Rowid, cursor, argsBase + 1);
        for (int i = 1; i < args.Count; i++)
            Compile(args[i], argsBase + 1 + i, ctx);
        b.AddOp4Str(Opcode.Function, args.Count + 1, argsBase, targetReg, function);
        return true;
    }
}
