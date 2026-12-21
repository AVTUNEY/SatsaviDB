using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class HashJoinPlan
    {
        public required Expr InnerKey { get; init; }
        public required Expr OuterKey { get; init; }
        public required Expr? InnerFilter { get; init; }
        public required int TableId { get; init; }
        public required int MatchReg { get; init; }
        public required int BuiltReg { get; init; }
        public required bool DependsOnlyOnInnerRows { get; init; }
    }

    private readonly record struct RowidBound(Expr Value, string Comparison);

    private static List<Expr> ConjunctsOf(Expr? condition)
    {
        var conjuncts = new List<Expr>();
        if (condition != null)
            SplitAndConjuncts(condition, conjuncts, conjuncts, static _ => true);
        return conjuncts;
    }

    private static bool HasRowidProbeResidual(IReadOnlyList<Expr?> joinConditions)
        => joinConditions.Any(condition => ConjunctsOf(condition).Count > 1);

    private static Expr? RowidProbeResidual(Expr? joinCondition, Expr probe)
    {
        List<Expr> conjuncts = ConjunctsOf(joinCondition);
        int served = conjuncts.FindIndex(term =>
            term.Args is { Count: 2 } sides && (ReferenceEquals(sides[0], probe) || ReferenceEquals(sides[1], probe)));
        if (served >= 0)
            conjuncts.RemoveAt(served);
        return CombineAndConjuncts(conjuncts);
    }

    private static HashJoinPlan? TryPlanHashJoin(
        Expr? joinCondition, int innerCursor, TableInfo? innerTable, int tableId, CompileContext ctx)
    {
        if (joinCondition == null || innerTable is { IsFts5: true } or { IsRTree: true } or { IsFts5Vocab: true })
            return null;

        (Expr Inner, Expr Outer)? key = TryGetHashJoinKey(joinCondition, innerCursor, ctx);
        List<Expr> filters = ConjunctsOf(joinCondition).FindAll(
            term => ExprReferencesOnlyCursor(term, innerCursor, ctx) && !CallsFunction(term));
        if (key == null && (!KeepsFewRows(filters) || FindRowidBounds(joinCondition, innerCursor, innerTable, ctx) != default))
            return null;

        var everyRow = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 };
        Expr innerKey = key?.Inner ?? everyRow;
        Expr? innerFilter = CombineAndConjuncts(filters);
        return new HashJoinPlan
        {
            InnerKey = innerKey,
            OuterKey = key?.Outer ?? everyRow,
            InnerFilter = innerFilter,
            TableId = tableId,
            MatchReg = ctx.AllocTemp(),
            BuiltReg = ctx.AllocTemp(),
            DependsOnlyOnInnerRows = (key == null || ExprReferencesOnlyCursor(innerKey, innerCursor, ctx)) &&
                                     ReadsOnlyStoredValues(innerKey) && ReadsOnlyStoredValues(innerFilter),
        };
    }

    private static bool ReadsOnlyStoredValues(Expr? expression)
    {
        if (expression == null)
            return true;
        if (expression.Kind is not (ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Blob or
            ExprKind.Lit_Null or ExprKind.Column or ExprKind.Rowid or ExprKind.Unary or ExprKind.Binary or
            ExprKind.Between or ExprKind.In_List or ExprKind.Like or ExprKind.Glob or ExprKind.Case or ExprKind.Cast or
            ExprKind.IsNull or ExprKind.IsNotNull or ExprKind.Row))
        {
            return false;
        }

        if (expression.SubSelect != null || expression.Over != null || !ReadsOnlyStoredValues(expression.LeftExpr) ||
            !ReadsOnlyStoredValues(expression.Filter))
        {
            return false;
        }

        if (expression.Args != null)
        {
            foreach (Expr argument in expression.Args)
            {
                if (!ReadsOnlyStoredValues(argument))
                    return false;
            }
        }

        return true;
    }

    private static bool CallsFunction(Expr? expression)
        => expression != null &&
           (expression.Kind is ExprKind.Function or ExprKind.Raise || CallsFunction(expression.LeftExpr) ||
            expression.Args?.Exists(CallsFunction) == true);

    private static bool KeepsFewRows(List<Expr> filters)
    {
        bool hasLower = false;
        bool hasUpper = false;
        foreach (Expr filter in filters)
        {
            if (filter.Kind is ExprKind.In_List or ExprKind.Between or ExprKind.IsNull or ExprKind.Like or ExprKind.Glob &&
                !filter.Negated)
                return true;
            if (filter.Kind != ExprKind.Binary)
                continue;
            if (filter.Name is "=" or "IS")
                return true;
            hasLower |= filter.Name is ">" or ">=";
            hasUpper |= filter.Name is "<" or "<=";
        }

        return hasLower && hasUpper;
    }

    private static void EmitHashJoinStart(HashJoinPlan?[] plans, VdbeBuilder b)
    {
        foreach (HashJoinPlan? plan in plans)
        {
            if (plan != null)
                b.AddOp2(Opcode.Integer, 0, plan.BuiltReg);
        }
    }

    private static void EmitHashJoinBuild(HashJoinPlan plan, int innerCursor, CompileContext ctx, VdbeBuilder b)
    {
        int ready = b.MakeLabel();
        b.AddOp2(Opcode.If, plan.BuiltReg, ready);
        b.AddOp2(Opcode.Integer, 1, plan.BuiltReg);
        int reusedReg = plan.DependsOnlyOnInnerRows ? ctx.AllocTemp() : 0;
        int buildOp = b.AddOp4(Opcode.BuildHashTable, 0, 0, reusedReg,
            new P4Union { P = new HashJoinSpec(innerCursor, 0, 0, plan.TableId) }, P4Type.HashTableSpec);
        if (plan.DependsOnlyOnInnerRows)
        {
            b.Vdbe.AOp[buildOp].P5 = VdbeExecutor.HashBuildReusable;
            b.AddOp2(Opcode.If, reusedReg, ready);
        }
        b.AddOp2(Opcode.Rewind, innerCursor, ready);
        int top = b.Vdbe.NOp;
        int skipRow = b.MakeLabel();
        int keyReg = ctx.AllocTemp();
        if (plan.InnerFilter != null)
        {
            ExprCompiler.Compile(plan.InnerFilter, keyReg, ctx);
            b.AddOp2(Opcode.IfNot, keyReg, skipRow);
        }

        ExprCompiler.Compile(plan.InnerKey, keyReg, ctx);
        b.AddOp3(Opcode.AddRowToHashTable, plan.TableId, innerCursor, keyReg);
        b.ResolveLabel(skipRow);
        b.AddOp2(Opcode.Next, innerCursor, top);
        b.ResolveLabel(ready);
    }

    private static int EmitInnerScanStart(
        Expr? condition, int cursor, int endLabel, TableInfo? table, CompileContext ctx, VdbeBuilder b,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        (RowidBound? lower, RowidBound? upper) = FindRowidBounds(condition, cursor, table, ctx);
        int upperReg = upper == null ? -1 : EmitRowidBound(upper.Value.Value, endLabel, ctx, b, columnRegs);
        if (lower == null)
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
        else
            b.AddOp4Int(lower.Value.Comparison == ">" ? Opcode.SeekGT : Opcode.SeekGE, cursor, endLabel,
                EmitRowidBound(lower.Value.Value, endLabel, ctx, b, columnRegs), 1);

        int top = b.Vdbe.NOp;
        if (upper != null)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, cursor, rowidReg);
            ExprCompiler.EmitRowidStop(
                b, upper.Value.Comparison == "<" ? Opcode.Ge : Opcode.Gt, rowidReg, endLabel, upperReg);
        }

        return top;
    }

    private static int EmitRowidBound(
        Expr value, int endLabel, CompileContext ctx, VdbeBuilder b, Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        int valueReg = ctx.AllocTemp();
        int boundReg = ctx.AllocTemp();
        CompileWithOptionalCache(value, valueReg, ctx, columnRegs);
        b.AddOp2(Opcode.SCopy, valueReg, boundReg);
        b.AddOp2(Opcode.IsNull, boundReg, endLabel);
        return boundReg;
    }

    private static (RowidBound? Lower, RowidBound? Upper) FindRowidBounds(
        Expr? condition, int cursor, TableInfo? table, CompileContext ctx)
    {
        RowidBound? lower = null;
        RowidBound? upper = null;
        if (table is not { RootPage: > 0, WithoutRowid: false, IsView: false, IsFts5: false, IsRTree: false, IsFts5Vocab: false })
            return default;

        void Add(Expr value, string comparison)
        {
            if (!ExprRefsOnlyOuterCursors(value, cursor, ctx))
                return;
            if (comparison is ">" or ">=")
                lower ??= new RowidBound(value, comparison);
            else
                upper ??= new RowidBound(value, comparison);
        }

        foreach (Expr term in ConjunctsOf(condition))
        {
            if (term.Args == null || term.Collation != null)
                continue;
            if (term.Kind == ExprKind.Between && !term.Negated && term.Args.Count == 3 && IsRowidOf(term.Args[0], cursor, ctx))
            {
                Add(term.Args[1], ">=");
                Add(term.Args[2], "<=");
            }
            else if (term.Kind == ExprKind.Binary && term.Name is "<" or "<=" or ">" or ">=" && term.Args.Count == 2)
            {
                if (IsRowidOf(term.Args[0], cursor, ctx))
                    Add(term.Args[1], term.Name);
                else if (IsRowidOf(term.Args[1], cursor, ctx))
                    Add(term.Args[0], term.Name.Replace('<', '#').Replace('>', '<').Replace('#', '>'));
            }
        }

        return (lower, upper);
    }

    private static bool IsRowidOf(Expr expression, int cursor, CompileContext ctx)
    {
        if (expression.Kind == ExprKind.Rowid)
            return expression.TableName != null && ctx.ResolveColumn(expression.TableName, "rowid").Item1 == cursor;
        if (expression.Kind != ExprKind.Column)
            return false;
        var (owner, _, column) = ctx.ResolveColumnFull(expression.TableName, expression.Name ?? "");
        return owner == cursor && column != null && IsIntegerPrimaryKey(column);
    }
}
