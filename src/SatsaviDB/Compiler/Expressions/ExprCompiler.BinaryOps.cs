using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    private static void CompileBinary(Expr expr, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        var op = expr.Name ?? "";
        var lhs = expr.Args![0];
        var rhs = expr.Args[1];

        if (TryCompileFtsMatch(expr, targetReg, ctx))
            return;

        if (op == "AND" || op == "OR")
        {
            int r1 = ctx.AllocTemp();
            int r2 = ctx.AllocTemp();
            Compile(lhs, r1, ctx);
            Compile(rhs, r2, ctx);
            b.AddOp3(op == "AND" ? Opcode.And : Opcode.Or, r1, r2, targetReg);
            return;
        }

        int lReg = ctx.AllocTemp();
        int rReg = ctx.AllocTemp();
        Compile(lhs, lReg, ctx);
        Compile(rhs, rReg, ctx);

        string? comparisonCollation = ComparisonCollation(lhs, rhs, ctx);
        Affinity comparisonAffinity = IsComparisonOperator(op) ? ComparisonAffinity(lhs, rhs, ctx) : Affinity.Blob;

        switch (op)
        {

            case "+": b.AddOp3(Opcode.Add, lReg, rReg, targetReg); break;
            case "-": b.AddOp3(Opcode.Subtract, lReg, rReg, targetReg); break;
            case "*": b.AddOp3(Opcode.Multiply, lReg, rReg, targetReg); break;
            case "/": b.AddOp3(Opcode.Divide, lReg, rReg, targetReg); break;
            case "%": b.AddOp3(Opcode.Remainder, lReg, rReg, targetReg); break;
            case "||": b.AddOp3(Opcode.Concat, lReg, rReg, targetReg); break;

            case "&": b.AddOp3(Opcode.BitAnd, lReg, rReg, targetReg); break;
            case "|": b.AddOp3(Opcode.BitOr, lReg, rReg, targetReg); break;
            case "<<": b.AddOp3(Opcode.ShiftLeft, lReg, rReg, targetReg); break;
            case ">>": b.AddOp3(Opcode.ShiftRight, lReg, rReg, targetReg); break;

            case "=":
            case "==":
                EmitComparison(Opcode.Eq, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "!=":
            case "<>":
                EmitComparison(Opcode.Ne, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "<":
                EmitComparison(Opcode.Lt, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "<=":
                EmitComparison(Opcode.Le, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case ">":
                EmitComparison(Opcode.Gt, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case ">=":
                EmitComparison(Opcode.Ge, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;

            case "IS":
                EmitIsComparison(false, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "IS NOT":
                EmitIsComparison(true, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;

            case "->":
            case "->>":
                b.AddOp4Str(Opcode.Function, 2, lReg, targetReg, op);
                break;

            case "MATCH":
                b.AddOp2(Opcode.Integer, 1, targetReg);
                break;

            default:
                b.AddOp2(Opcode.Null, 0, targetReg);
                break;
        }
    }

    internal static string? ComparisonCollation(Expr lhs, Expr rhs, CompileContext ctx)
    {
        string? collation = lhs.Collation ?? rhs.Collation ?? ColumnCollation(lhs, ctx) ?? ColumnCollation(rhs, ctx);
        return IndexInfo.IsBinaryCollation(collation) ? null : collation!.ToUpperInvariant();
    }

    internal static Expr CollatedOperand(Expr e)
    {
        while (e.Collation == null && (e.Kind == ExprKind.Cast || e is { Kind: ExprKind.Unary, Name: "+" }))
            e = e.Args![0];
        return e;
    }

    internal static string? ColumnCollation(Expr e, CompileContext ctx)
    {
        e = CollatedOperand(e);
        if (e.Collation != null)
            return e.Collation;
        if (e.Kind == ExprKind.Variable)
            return e.OuterCollation;
        if (e.Kind != ExprKind.Column)
            return null;
        ColumnInfo? info = ReadColumn(e, ctx);
        return info == null ? null : info.Collation ?? "BINARY";
    }

    internal static int EmitCompareJump(VdbeBuilder b, Opcode cmpOp, int lReg, int label, int rReg, string? collation, Affinity affinity = Affinity.Blob)
    {
        int addr = collation == null
            ? b.AddOp3(cmpOp, lReg, label, rReg)
            : b.AddOp4(cmpOp, lReg, label, rReg, new P4Union { Z = collation }, P4Type.Static);
        ApplyComparisonAffinity(b, addr, affinity);
        return addr;
    }

    private static void EmitComparison(Opcode cmpOp, int lReg, int rReg, int targetReg, CompileContext ctx, string? collation = null, Affinity affinity = Affinity.Blob)
    {
        var b = ctx.Builder;
        int nullL = b.MakeLabel();
        int trueL = b.MakeLabel();
        int doneL = b.MakeLabel();

        b.AddOp2(Opcode.IsNull, lReg, nullL);
        b.AddOp2(Opcode.IsNull, rReg, nullL);
        EmitCompareJump(b, cmpOp, lReg, trueL, rReg, collation, affinity);
        b.AddOp2(Opcode.Integer, 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);
        b.ResolveLabel(trueL);
        b.AddOp2(Opcode.Integer, 1, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);
        b.ResolveLabel(nullL);
        b.AddOp2(Opcode.Null, 0, targetReg);
        b.ResolveLabel(doneL);
    }

    internal static bool TryEmitJumpIfFalse(
        Expr expr,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        if (expr.Kind == ExprKind.Exists)
            return TryEmitExistsJumpIfFalse(expr, falseLabel, ctx, columnRegs);

        if (expr.Kind is ExprKind.IsNull or ExprKind.IsNotNull &&
            expr.Args is { Count: 1 })
        {
            int valueReg = ctx.AllocTemp();
            CompileForPredicate(expr.Args[0], valueReg, ctx, columnRegs);
            ctx.Builder.AddOp2(expr.Kind == ExprKind.IsNull ? Opcode.NotNull : Opcode.IsNull, valueReg, falseLabel);
            return true;
        }

        if (expr.Kind == ExprKind.Unary &&
            SqlIdentifier.Equals(expr.Name, "NOT") &&
            expr.Args is { Count: 1 } &&
            expr.Args[0].Kind == ExprKind.Exists)
        {
            return TryEmitExistsJumpIfTrue(expr.Args[0], falseLabel, ctx, columnRegs);
        }

        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2 ||
            TryResolveFtsMatch(expr, ctx, out _, out _, out _))
            return false;

        var op = expr.Name ?? "";
        if (SqlIdentifier.Equals(op, "AND"))
        {
            EmitJumpIfFalse(expr.Args[0], falseLabel, ctx, columnRegs);
            EmitJumpIfFalse(expr.Args[1], falseLabel, ctx, columnRegs);
            return true;
        }

        if (SqlIdentifier.Equals(op, "OR"))
        {
            int trueLabel = ctx.Builder.MakeLabel();
            EmitJumpIfTrue(expr.Args[0], trueLabel, ctx, columnRegs);
            var readBeforeSecondOperand = columnRegs == null ? null : new Dictionary<(int Cursor, int Column), int>(columnRegs);
            EmitJumpIfFalse(expr.Args[1], falseLabel, ctx, readBeforeSecondOperand);
            ctx.Builder.ResolveLabel(trueLabel);
            return true;
        }

        if (TryEmitScaledIntegerColumnJumpIfFalse(expr.Args[0], expr.Args[1], op, falseLabel, ctx, columnRegs) ||
            TryEmitIntegerImmediateJumpIfFalse(expr.Args[0], expr.Args[1], op, falseLabel, ctx, columnRegs) ||
            TryEmitIntegerImmediateJumpIfFalse(expr.Args[1], expr.Args[0], FlipComparisonOp(op), falseLabel, ctx, columnRegs))
        {
            return true;
        }

        var falseOp = op switch
        {
            "=" or "==" => Opcode.Ne,
            "!=" or "<>" => Opcode.Eq,
            "<" => Opcode.Ge,
            "<=" => Opcode.Gt,
            ">" => Opcode.Le,
            ">=" => Opcode.Lt,
            _ => (Opcode)0
        };
        if (falseOp == 0)
            return false;

        int lReg = ctx.AllocTemp();
        int rReg = ctx.AllocTemp();
        CompileForPredicate(expr.Args[0], lReg, ctx, columnRegs);
        CompileForPredicate(expr.Args[1], rReg, ctx, columnRegs);
        int addr = EmitCompareJump(ctx.Builder, falseOp, lReg, falseLabel, rReg,
            ComparisonCollation(expr.Args[0], expr.Args[1], ctx), ComparisonAffinity(expr.Args[0], expr.Args[1], ctx));
        ctx.Builder.Vdbe.AOp[addr].P5 |= 0x10;
        return true;
    }

    private static void EmitJumpIfFalse(
        Expr expr, int falseLabel, CompileContext ctx, Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (TryEmitJumpIfFalse(expr, falseLabel, ctx, columnRegs))
            return;
        int valueReg = ctx.AllocTemp();
        CompileForPredicate(expr, valueReg, ctx, columnRegs);
        ctx.Builder.AddOp2(Opcode.IfNot, valueReg, falseLabel);
    }

    private static void EmitJumpIfTrue(
        Expr expr, int trueLabel, CompileContext ctx, Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (TryEmitJumpIfTrue(expr, trueLabel, ctx, columnRegs))
            return;
        int valueReg = ctx.AllocTemp();
        CompileForPredicate(expr, valueReg, ctx, columnRegs);
        ctx.Builder.AddOp2(Opcode.If, valueReg, trueLabel);
    }

    private static bool TryEmitIntegerImmediateJumpIfFalse(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (columnExpr.Kind != ExprKind.Column ||
            literalExpr.Kind != ExprKind.Lit_Int ||
            literalExpr.IntVal < int.MinValue ||
            literalExpr.IntVal > int.MaxValue)
        {
            return false;
        }

        var falseOp = op switch
        {
            "=" or "==" => Opcode.NeInt,
            "!=" or "<>" => Opcode.EqInt,
            "<" => Opcode.GeInt,
            "<=" => Opcode.GtInt,
            ">" => Opcode.LeInt,
            ">=" => Opcode.LtInt,
            _ => (Opcode)0
        };
        if (falseOp == 0)
            return false;

        var (_, _, colInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (colInfo == null || !IsIntegerColumn(colInfo))
            return false;

        int lReg = ctx.AllocTemp();
        CompileForPredicate(columnExpr, lReg, ctx, columnRegs);
        int addr = ctx.Builder.AddOp3(falseOp, lReg, falseLabel, (int)literalExpr.IntVal);
        ctx.Builder.Vdbe.AOp[addr].P5 = 0x10;
        return true;
    }

    private static bool TryEmitScaledIntegerColumnJumpIfFalse(
        Expr lhs,
        Expr rhs,
        string op,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (rhs.Kind != ExprKind.Lit_Int ||
            rhs.IntVal < int.MinValue ||
            rhs.IntVal > int.MaxValue ||
            !TryGetPositiveIntegerScale(lhs, out var columnExpr, out long scale))
        {
            return false;
        }

        if (scale <= 0 || scale > int.MaxValue)
            return false;

        var (_, _, colInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (colInfo == null || !IsIntegerColumn(colInfo))
            return false;

        long rhsVal = rhs.IntVal;
        long threshold;
        Opcode falseOp;
        switch (op)
        {
            case ">":
                threshold = FloorDiv(rhsVal, scale);
                falseOp = Opcode.LeInt;
                break;
            case ">=":
                threshold = CeilDiv(rhsVal, scale);
                falseOp = Opcode.LtInt;
                break;
            case "<":
                threshold = CeilDiv(rhsVal, scale);
                falseOp = Opcode.GeInt;
                break;
            case "<=":
                threshold = FloorDiv(rhsVal, scale);
                falseOp = Opcode.GtInt;
                break;
            default:
                return false;
        }

        if (threshold < int.MinValue || threshold > int.MaxValue)
            return false;

        int lReg = ctx.AllocTemp();
        CompileForPredicate(columnExpr, lReg, ctx, columnRegs);
        int addr = ctx.Builder.AddOp3(falseOp, lReg, falseLabel, (int)threshold);
        ctx.Builder.Vdbe.AOp[addr].P5 = 0x10;
        return true;
    }

    private static bool TryGetPositiveIntegerScale(Expr expr, out Expr columnExpr, out long scale)
    {
        columnExpr = null!;
        scale = 0;
        if (expr.Kind != ExprKind.Binary ||
            expr.Name != "*" ||
            expr.Args == null ||
            expr.Args.Count != 2)
        {
            return false;
        }

        if (expr.Args[0].Kind == ExprKind.Column && expr.Args[1].Kind == ExprKind.Lit_Int)
        {
            columnExpr = expr.Args[0];
            scale = expr.Args[1].IntVal;
            return scale > 0;
        }

        if (expr.Args[1].Kind == ExprKind.Column && expr.Args[0].Kind == ExprKind.Lit_Int)
        {
            columnExpr = expr.Args[1];
            scale = expr.Args[0].IntVal;
            return scale > 0;
        }

        return false;
    }

    private static long FloorDiv(long value, long divisor)
    {
        long q = value / divisor;
        long r = value % divisor;
        return r != 0 && ((r < 0) != (divisor < 0)) ? q - 1 : q;
    }

    private static long CeilDiv(long value, long divisor)
    {
        long q = value / divisor;
        long r = value % divisor;
        return r != 0 && ((r > 0) == (divisor > 0)) ? q + 1 : q;
    }

    private static string FlipComparisonOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op,
    };

    private static bool IsIntegerColumn(ColumnInfo col)
        => QueryPlanningHelpers.IsIntegerPrimaryKey(col) ||
           (col.TypeName ?? "").StartsWith("INT", StringComparison.OrdinalIgnoreCase);

    private static bool TryEmitJumpIfTrue(
        Expr expr,
        int trueLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (expr.Kind is ExprKind.IsNull or ExprKind.IsNotNull &&
            expr.Args is { Count: 1 })
        {
            int valueReg = ctx.AllocTemp();
            CompileForPredicate(expr.Args[0], valueReg, ctx, columnRegs);
            ctx.Builder.AddOp2(expr.Kind == ExprKind.IsNull ? Opcode.IsNull : Opcode.NotNull, valueReg, trueLabel);
            return true;
        }

        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2 ||
            TryResolveFtsMatch(expr, ctx, out _, out _, out _))
            return false;

        var op = expr.Name ?? "";
        var trueOp = op switch
        {
            "=" or "==" => Opcode.Eq,
            "!=" or "<>" => Opcode.Ne,
            "<" => Opcode.Lt,
            "<=" => Opcode.Le,
            ">" => Opcode.Gt,
            ">=" => Opcode.Ge,
            _ => (Opcode)0
        };
        if (trueOp == 0)
            return false;

        int lReg = ctx.AllocTemp();
        int rReg = ctx.AllocTemp();
        CompileForPredicate(expr.Args[0], lReg, ctx, columnRegs);
        CompileForPredicate(expr.Args[1], rReg, ctx, columnRegs);
        EmitCompareJump(ctx.Builder, trueOp, lReg, trueLabel, rReg,
            ComparisonCollation(expr.Args[0], expr.Args[1], ctx), ComparisonAffinity(expr.Args[0], expr.Args[1], ctx));
        return true;
    }

    private static bool InListNeedsCollation(Expr expr, CompileContext ctx)
    {
        for (int i = 1; i < expr.Args!.Count; i++)
            if (InListCollation(expr, i, ctx) != null)
                return true;
        return false;
    }

    internal static string? InListCollation(Expr expr, int element, CompileContext ctx)
    {
        var lhs = expr.Args![0];
        if (expr.Args.Count == 2)
            return ComparisonCollation(lhs, expr.Args[element], ctx);
        string? collation = lhs.Collation ?? ColumnCollation(lhs, ctx);
        return IndexInfo.IsBinaryCollation(collation) ? null : collation!.ToUpperInvariant();
    }

    private static void CompileReadingCachedColumns(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var outerCache = ctx.CachedColumns;
        ctx.CachedColumns = columnRegs ?? outerCache;
        try
        {
            Compile(expr, targetReg, ctx);
        }
        finally
        {
            ctx.CachedColumns = outerCache;
        }
    }

    private static void CompileForPredicate(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (expr.Kind != ExprKind.Column || TriggerRowColumn(expr, ctx) != null)
        {
            CompileReadingCachedColumns(expr, targetReg, ctx, columnRegs);
            return;
        }

        var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (colInfo == null && CompileContext.IsRowidName(expr.Name) &&
            ctx.TryResolveRowidCursor(expr.TableName, out int rowidCursor))
        {
            ctx.Builder.AddOp2(Opcode.Rowid, rowidCursor, targetReg);
            return;
        }
        if (columnRegs != null && columnRegs.TryGetValue((cursor, col), out int cachedReg))
        {
            ctx.Builder.AddOp2(Opcode.SCopy, cachedReg, targetReg);
            return;
        }

        if (TryCompileColumnReadOverride(ctx, cursor, col, targetReg))
        {
            columnRegs?[(cursor, col)] = targetReg;
            return;
        }

        if (colInfo?.IsGenerated == true && !colInfo.IsStored && colInfo.GeneratedExpr != null)
        {
            CompileVirtualGeneratedColumn(colInfo, targetReg, ctx);
            return;
        }

        if (colInfo != null && QueryPlanningHelpers.IsIntegerPrimaryKey(colInfo))
        {
            ctx.Builder.AddOp2(Opcode.Rowid, cursor, targetReg);
            columnRegs?[(cursor, col)] = targetReg;
            return;
        }

        if (HasMissingFieldDefault(colInfo))
            EmitTableColumnRead(ctx.Builder, cursor, col, colInfo, targetReg);
        else
            ctx.Builder.AddOp3(Opcode.FastColumn, cursor, col, targetReg);
        columnRegs?[(cursor, col)] = targetReg;
    }

    internal static void CompileWithColumnCache(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (expr.Kind == ExprKind.Column)
        {
            CompileForPredicate(expr, targetReg, ctx, columnRegs);
            return;
        }

        if (expr.Kind == ExprKind.In_List && expr.Args != null && expr.Args.Count > 0)
        {
            CompileInListWithColumnCache(expr, targetReg, ctx, columnRegs);
            return;
        }

        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
        {
            CompileReadingCachedColumns(expr, targetReg, ctx, columnRegs);
            return;
        }

        var b = ctx.Builder;
        var op = expr.Name ?? "";
        var lhs = expr.Args[0];
        var rhs = expr.Args[1];
        if (!CanCompileBinaryWithColumnCache(op))
        {
            CompileReadingCachedColumns(expr, targetReg, ctx, columnRegs);
            return;
        }

        if (op == "AND" || op == "OR")
        {
            int r1 = ctx.AllocTemp();
            int r2 = ctx.AllocTemp();
            CompileWithColumnCache(lhs, r1, ctx, columnRegs);
            CompileWithColumnCache(rhs, r2, ctx, columnRegs);
            b.AddOp3(op == "AND" ? Opcode.And : Opcode.Or, r1, r2, targetReg);
            return;
        }

        int lReg = ctx.AllocTemp();
        int rReg = ctx.AllocTemp();
        CompileWithColumnCache(lhs, lReg, ctx, columnRegs);
        CompileWithColumnCache(rhs, rReg, ctx, columnRegs);

        string? comparisonCollation = ComparisonCollation(lhs, rhs, ctx);
        Affinity comparisonAffinity = IsComparisonOperator(op) ? ComparisonAffinity(lhs, rhs, ctx) : Affinity.Blob;

        switch (op)
        {
            case "+": b.AddOp3(Opcode.Add, lReg, rReg, targetReg); break;
            case "-": b.AddOp3(Opcode.Subtract, lReg, rReg, targetReg); break;
            case "*": b.AddOp3(Opcode.Multiply, lReg, rReg, targetReg); break;
            case "/": b.AddOp3(Opcode.Divide, lReg, rReg, targetReg); break;
            case "%": b.AddOp3(Opcode.Remainder, lReg, rReg, targetReg); break;
            case "||": b.AddOp3(Opcode.Concat, lReg, rReg, targetReg); break;
            case "&": b.AddOp3(Opcode.BitAnd, lReg, rReg, targetReg); break;
            case "|": b.AddOp3(Opcode.BitOr, lReg, rReg, targetReg); break;
            case "<<": b.AddOp3(Opcode.ShiftLeft, lReg, rReg, targetReg); break;
            case ">>": b.AddOp3(Opcode.ShiftRight, lReg, rReg, targetReg); break;
            case "=":
            case "==":
                EmitComparison(Opcode.Eq, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "!=":
            case "<>":
                EmitComparison(Opcode.Ne, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "<":
                EmitComparison(Opcode.Lt, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "<=":
                EmitComparison(Opcode.Le, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case ">":
                EmitComparison(Opcode.Gt, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case ">=":
                EmitComparison(Opcode.Ge, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "IS":
                EmitIsComparison(false, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
            case "IS NOT":
                EmitIsComparison(true, lReg, rReg, targetReg, ctx, comparisonCollation, comparisonAffinity); break;
        }
    }

    private static void CompileInListWithColumnCache(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var args = expr.Args!;
        var b = ctx.Builder;
        int nVals = args.Count - 1;
        if (nVals == 0)
        {
            b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
            return;
        }

        bool allConst = nVals >= 4 && !InListNeedsCollation(expr, ctx);
        if (allConst)
        {
            for (int i = 1; i <= nVals; i++)
            {
                if (!IsCompileTimeConst(args[i]))
                {
                    allConst = false;
                    break;
                }
            }
        }

        if (allConst)
        {
            int setReg = ctx.AllocTemp();
            int hasNullReg = ctx.AllocTemp();
            int valReg = ctx.AllocTemp();
            int skipBuild = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, setReg, skipBuild);
            b.AddOp2(Opcode.Integer, 0, hasNullReg);
            for (int i = 1; i <= nVals; i++)
            {
                CompileWithColumnCache(args[i], valReg, ctx, columnRegs);
                int nonNullValue = b.MakeLabel();
                int valueDone = b.MakeLabel();
                b.AddOp2(Opcode.NotNull, valReg, nonNullValue);
                b.AddOp2(Opcode.Integer, 1, hasNullReg);
                b.AddOp2(Opcode.Goto, 0, valueDone);
                b.ResolveLabel(nonNullValue);
                EmitValueAffinity(b, valReg, InListAffinity(expr, ctx));
                b.AddOp3(Opcode.EphAdd, setReg, 0, valReg);
                b.ResolveLabel(valueDone);
            }
            b.AddOp2(Opcode.Integer, 1, setReg);
            b.ResolveLabel(skipBuild);

            int lhsReg = ctx.AllocTemp();
            CompileWithColumnCache(args[0], lhsReg, ctx, columnRegs);
            EmitValueAffinity(b, lhsReg, InListAffinity(expr, ctx));
            int nullLabel = b.MakeLabel();
            int foundLabel = b.MakeLabel();
            int noNullLabel = b.MakeLabel();
            int endLabel = b.MakeLabel();
            b.AddOp2(Opcode.IsNull, lhsReg, nullLabel);
            b.AddOp3(Opcode.EphHas, setReg, foundLabel, lhsReg);
            b.AddOp2(Opcode.IfNot, hasNullReg, noNullLabel);
            b.AddOp2(Opcode.Null, 0, targetReg);
            b.AddOp2(Opcode.Goto, 0, endLabel);
            b.ResolveLabel(noNullLabel);
            b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
            b.AddOp2(Opcode.Goto, 0, endLabel);
            b.ResolveLabel(foundLabel);
            b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
            b.AddOp2(Opcode.Goto, 0, endLabel);
            b.ResolveLabel(nullLabel);
            b.AddOp2(Opcode.Null, 0, targetReg);
            b.ResolveLabel(endLabel);
            return;
        }

        int lhsReg2 = ctx.AllocTemp();
        CompileWithColumnCache(args[0], lhsReg2, ctx, columnRegs);
        var conditionalRegs = columnRegs == null ? null : new Dictionary<(int Cursor, int Column), int>(columnRegs);

        int hasNullReg2 = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, hasNullReg2);
        int nullLabel2 = b.MakeLabel();
        int foundLabel2 = b.MakeLabel();
        int noNullLabel2 = b.MakeLabel();
        int endLabel2 = b.MakeLabel();
        b.AddOp2(Opcode.IsNull, lhsReg2, nullLabel2);

        for (int i = 1; i < args.Count; i++)
        {
            int valReg = ctx.AllocTemp();
            CompileWithColumnCache(args[i], valReg, ctx, conditionalRegs);
            int nonNullValue = b.MakeLabel();
            int valueDone = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, valReg, nonNullValue);
            b.AddOp2(Opcode.Integer, 1, hasNullReg2);
            b.AddOp2(Opcode.Goto, 0, valueDone);
            b.ResolveLabel(nonNullValue);
            EmitCompareJump(b, Opcode.Eq, lhsReg2, foundLabel2, valReg, InListCollation(expr, i, ctx), InListAffinity(expr, ctx));
            b.ResolveLabel(valueDone);
        }

        b.AddOp2(Opcode.IfNot, hasNullReg2, noNullLabel2);
        b.AddOp2(Opcode.Null, 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, endLabel2);
        b.ResolveLabel(noNullLabel2);
        b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, endLabel2);
        b.ResolveLabel(foundLabel2);
        b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
        b.AddOp2(Opcode.Goto, 0, endLabel2);
        b.ResolveLabel(nullLabel2);
        b.AddOp2(Opcode.Null, 0, targetReg);
        b.ResolveLabel(endLabel2);
    }

    private static bool IsComparisonOperator(string op) => op switch
    {
        "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=" or "IS" or "IS NOT" => true,
        _ => false,
    };

    private static bool CanCompileBinaryWithColumnCache(string op) => op switch
    {
        "AND" or "OR" or
        "+" or "-" or "*" or "/" or "%" or "||" or
        "&" or "|" or "<<" or ">>" or
        "=" or "==" or "!=" or "<>" or
        "<" or "<=" or ">" or ">=" or
        "IS" or "IS NOT" => true,
        _ => false,
    };

    internal static bool TryCopyCachedColumn(
        Expr expr,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (columnRegs == null || expr.Kind != ExprKind.Column)
            return false;

        var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (colInfo == null || (colInfo.IsGenerated && !colInfo.IsStored))
            return false;
        if (!columnRegs.TryGetValue((cursor, col), out int sourceReg))
            return false;

        ctx.Builder.AddOp2(Opcode.SCopy, sourceReg, targetReg);
        return true;
    }

    private static void EmitIsComparison(bool isNot, int lReg, int rReg, int targetReg, CompileContext ctx, string? collation = null, Affinity affinity = Affinity.Blob)
    {
        var b = ctx.Builder;
        int lNullL = b.MakeLabel();
        int oneNullL = b.MakeLabel();
        int sameL = b.MakeLabel();
        int doneL = b.MakeLabel();

        b.AddOp2(Opcode.IsNull, lReg, lNullL);

        b.AddOp2(Opcode.IsNull, rReg, oneNullL);

        EmitCompareJump(b, Opcode.Eq, lReg, sameL, rReg, collation, affinity);

        b.ResolveLabel(oneNullL);
        b.AddOp2(Opcode.Integer, isNot ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);

        b.ResolveLabel(lNullL);
        b.AddOp2(Opcode.IsNull, rReg, sameL);

        b.AddOp2(Opcode.Integer, isNot ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);

        b.ResolveLabel(sameL);
        b.AddOp2(Opcode.Integer, isNot ? 0 : 1, targetReg);
        b.ResolveLabel(doneL);
    }

    private static void CompileCase(Expr expr, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        IReadOnlyList<Expr> args = expr.Args is null ? Array.Empty<Expr>() : expr.Args;
        int doneL = b.MakeLabel();


        int condReg = -1;
        if (expr.LeftExpr != null)
        {
            condReg = ctx.AllocTemp();
            Compile(expr.LeftExpr, condReg, ctx);
        }

        bool hasElse = args.Count % 2 == 1;
        int nPairs = hasElse ? args.Count - 1 : args.Count;

        for (int i = 0; i < nPairs; i += 2)
        {
            int whenReg = ctx.AllocTemp();
            Compile(args[i], whenReg, ctx);

            int nextCaseL = b.MakeLabel();

            if (condReg >= 0)
            {
                b.AddOp2(Opcode.IsNull, condReg, nextCaseL);
                b.AddOp2(Opcode.IsNull, whenReg, nextCaseL);
                EmitCompareJump(b, Opcode.Ne, condReg, nextCaseL, whenReg,
                    ComparisonCollation(expr.LeftExpr!, args[i], ctx), ComparisonAffinity(expr.LeftExpr!, args[i], ctx));
            }
            else
            {
                b.AddOp2(Opcode.IfNot, whenReg, nextCaseL);
            }

            Compile(args[i + 1], targetReg, ctx);
            b.AddOp2(Opcode.Goto, 0, doneL);
            b.ResolveLabel(nextCaseL);
        }

        if (hasElse)
            Compile(args[args.Count - 1], targetReg, ctx);
        else
            b.AddOp2(Opcode.Null, 0, targetReg);

        b.ResolveLabel(doneL);
    }

    private static string? GetCollation(Expr e, CompileContext ctx)
    {
        e = CollatedOperand(e);
        if (e.Collation != null) return e.Collation;
        if (e.Kind == ExprKind.Column)
            return ReadColumn(e, ctx)?.Collation;
        return null;
    }

    private static ColumnInfo? ReadColumn(Expr e, CompileContext ctx)
        => TriggerRowColumn(e, ctx) ?? ctx.ResolveColumnFull(e.TableName, e.Name ?? "").colInfo;

    internal static string? GetOrderByCollation(Expr e, CompileContext ctx) => GetCollation(e, ctx);

    private static string TypeNameToAffinity(string typeName) => DeclaredTypeAffinity(typeName) switch
    {
        Affinity.Integer => "D",
        Affinity.Real => "E",
        Affinity.Text => "B",
        Affinity.Blob => "A",
        _ => "C",
    };

    private static byte[] HexDecode(string hex)
    {
        if (hex.Length % 2 != 0) hex = "0" + hex;
        var result = new byte[hex.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            int hi = CharToHex(hex[i * 2]);
            int lo = CharToHex(hex[i * 2 + 1]);
            result[i] = (byte)((hi << 4) | lo);
        }
        return result;
    }

    private static int CharToHex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => 0,
    };

}

internal partial class CompileContext
{
    public HashJoinCompilationState? HashJoinState { get; set; }

    public void InitializeHashJoinState()
    {
        HashJoinState = new HashJoinCompilationState
        {
            TablePool = new HashJoinTablePool(50)
        };
    }

    public void RegisterHashJoin(
        int joinIndex,
        int innerCursor,
        List<Expr> outerKeys,
        List<Expr> innerKeys)
    {
        HashJoinState ??= new HashJoinCompilationState();

        int hashTableReg = AllocTemp();
        int keyReg = AllocTemp();

        HashJoinState.HashJoins[joinIndex] = new HashJoinInfo
        {
            JoinIndex = joinIndex,
            InnerCursor = innerCursor,
            HashTableReg = hashTableReg,
            KeyReg = keyReg,
            OuterKeyExprs = outerKeys,
            InnerKeyExprs = innerKeys
        };
    }

    public HashJoinInfo? GetHashJoinInfo(int joinIndex)
    {
        return HashJoinState?.HashJoins.TryGetValue(joinIndex, out var info) == true ? info : null;
    }
}


internal class HashJoinCompilationState
{
    public Dictionary<int, HashJoinInfo> HashJoins { get; } = new();

    public HashJoinTablePool? TablePool { get; set; }
}

internal class HashJoinInfo
{
    public int JoinIndex { get; set; }
    public int InnerCursor { get; set; }
    public int HashTableReg { get; set; }
    public int KeyReg { get; set; }
    public List<Expr> OuterKeyExprs { get; set; } = new();
    public List<Expr> InnerKeyExprs { get; set; } = new();

    public override string ToString() =>
        $"HashJoin(idx={JoinIndex}, keys={OuterKeyExprs.Count}, cursor={InnerCursor})";
}
