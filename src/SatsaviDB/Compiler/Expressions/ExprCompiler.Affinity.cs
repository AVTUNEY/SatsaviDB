using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    internal static Affinity ExpressionAffinity(Expr expr, CompileContext ctx)
    {
        switch (expr.Kind)
        {
            case ExprKind.Column:
                {
                    if (TriggerRowColumn(expr, ctx) is { } rowColumn)
                        return QueryPlanningHelpers.IsIntegerPrimaryKey(rowColumn) ? Affinity.Integer : Affinity.None;
                    ColumnInfo? column = ResolveAffinityColumn(expr, ctx);
                    if (column == null)
                        return SqlIdentifier.IsRowidName(expr.Name) ? Affinity.Integer : Affinity.None;
                    return ColumnComparisonAffinity(column);
                }
            case ExprKind.Rowid:
                return Affinity.Integer;
            case ExprKind.Variable:
                return expr.OuterAffinity;
            case ExprKind.Cast:
                return CastAffinity(expr.CastType);
            case ExprKind.Subquery:
                return expr.SubSelect == null ? Affinity.None : SelectColumnAffinity(expr.SubSelect, 0, ctx);
            case ExprKind.Function when IsAffinityTransparentFunction(expr):
                return ExpressionAffinity(expr.Args![0], ctx);
            default:
                return Affinity.None;
        }
    }

    internal static Affinity ComparisonAffinity(Expr lhs, Expr rhs, CompileContext ctx)
        => CombineComparisonAffinity(ExpressionAffinity(lhs, ctx), ExpressionAffinity(rhs, ctx));

    internal static Affinity CombineComparisonAffinity(Affinity left, Affinity right)
    {
        if (left != Affinity.None && right != Affinity.None)
            return IsNumericAffinity(left) || IsNumericAffinity(right) ? Affinity.Numeric : Affinity.Blob;
        Affinity single = left != Affinity.None ? left : right;
        if (IsNumericAffinity(single))
            return Affinity.Numeric;
        return single == Affinity.Text ? Affinity.Text : Affinity.Blob;
    }

    internal static Affinity InListAffinity(Expr inExpr, CompileContext ctx)
        => CombineComparisonAffinity(ExpressionAffinity(inExpr.Args![0], ctx), Affinity.None);

    internal static Affinity InSelectAffinity(Expr inExpr, CompileContext ctx)
    {
        Affinity left = ExpressionAffinity(inExpr.Args![0], ctx);
        Affinity right = inExpr.SubSelect == null ? Affinity.None : SelectColumnAffinity(inExpr.SubSelect, 0, ctx);
        return CombineComparisonAffinity(left, right);
    }

    internal static int InSubqueryMode(Affinity comparisonAffinity, int collationCode)
        => 4 | (ConvertsOperands(comparisonAffinity) ? (int)comparisonAffinity << 8 : 0) | (collationCode << 16);

    internal static string? InSelectCollation(Expr inExpr, CompileContext ctx)
    {
        var lhs = inExpr.Args![0];
        Expr? rhs = inExpr.SubSelect is { } sub && sub.Columns.Count > 0 ? sub.Columns[0].Expression : null;
        string? collation = lhs.Collation ?? rhs?.Collation ?? ColumnCollation(lhs, ctx);
        if (collation == null && rhs is { Kind: ExprKind.Column } && inExpr.SubSelect != null)
            collation = SelectColumnCollation(inExpr.SubSelect, rhs, ctx);
        return IndexInfo.IsBinaryCollation(collation) ? null : collation!.ToUpperInvariant();
    }

    private static string? SelectColumnCollation(Select select, Expr column, CompileContext outer)
    {
        var scope = BuildSelectScope(select, outer);
        var info = ResolveAffinityColumn(column, scope) ?? ResolveAffinityColumn(column, outer);
        return info?.Collation;
    }

    internal static CompileContext BuildSelectScope(Select select, CompileContext outer)
    {
        var scope = new CompileContext { Builder = outer.Builder, Schema = outer.Schema };
        foreach (var item in select.From)
        {
            if (item.TableName == null || item.SubSelect != null || item.ValuesList != null || item.FuncName != null)
                continue;
            var table = outer.Schema.FindTable(item.TableName, item.SchemaName ?? "main");
            if (table != null && !table.IsView)
                scope.Tables.Add((item.Alias ?? item.TableName, table, -1));
        }
        return scope;
    }

    internal static bool ProbeKeyNeedsNoConversion(ColumnInfo innerColumn, Expr outerKey, CompileContext ctx)
    {
        Affinity inner = ColumnComparisonAffinity(innerColumn);
        Affinity outer = ExpressionAffinity(outerKey, ctx);
        Affinity comparison = CombineComparisonAffinity(inner, outer);
        if (!ConvertsOperands(comparison))
            return true;
        if (outer == Affinity.None)
            outer = LiteralValueClass(outerKey);
        if (comparison == Affinity.Text)
            return inner == Affinity.Text && outer == Affinity.Text;
        return IsNumericAffinity(inner) && IsNumericAffinity(outer);
    }

    internal static Affinity ProbeKeyAffinity(ColumnInfo innerColumn, Expr outerKey, CompileContext ctx)
        => CombineComparisonAffinity(ColumnComparisonAffinity(innerColumn), ExpressionAffinity(outerKey, ctx));

    internal static bool IndexColumnServesComparison(ColumnInfo innerColumn, Expr outerKey, CompileContext ctx)
    {
        Affinity comparison = ProbeKeyAffinity(innerColumn, outerKey, ctx);
        if (!ConvertsOperands(comparison))
            return true;
        Affinity inner = ColumnComparisonAffinity(innerColumn);
        return comparison == Affinity.Text ? inner == Affinity.Text : IsNumericAffinity(inner);
    }

    internal static void ForgetConvertedColumn(
        Expr expr, int register, Affinity conversion, CompileContext ctx, Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        if (columnRegs == null || expr.Kind != ExprKind.Column)
            return;
        var (cursor, column, info) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (!columnRegs.TryGetValue((cursor, column), out int cached) || cached != register)
            return;
        bool keepsValue = info != null && (conversion == Affinity.Integer
            ? info.IsRowidAlias || (info.ResultAffinity == null && DeclaredTypeAffinity(info.TypeName) == Affinity.Integer)
            : ColumnComparisonAffinity(info) == conversion);
        if (!keepsValue)
            columnRegs.Remove((cursor, column));
    }

    internal static void CompileProbeKey(Expr outerKey, int targetReg, CompileContext ctx, ColumnInfo innerColumn)
    {
        Compile(outerKey, targetReg, ctx);
        EmitValueAffinity(ctx.Builder, targetReg, ProbeKeyAffinity(innerColumn, outerKey, ctx));
    }

    private static Affinity LiteralValueClass(Expr expr) => expr.Kind switch
    {
        ExprKind.Lit_Int or ExprKind.Lit_Float => Affinity.Numeric,
        ExprKind.Lit_String => Affinity.Text,
        _ => Affinity.None,
    };

    internal static bool IsNumericAffinity(Affinity affinity)
        => affinity is Affinity.Numeric or Affinity.Integer or Affinity.Real;

    internal static bool ConvertsOperands(Affinity comparisonAffinity)
        => comparisonAffinity == Affinity.Text || IsNumericAffinity(comparisonAffinity);

    internal static void ApplyComparisonAffinity(VdbeBuilder b, int addr, Affinity comparisonAffinity)
    {
        if (ConvertsOperands(comparisonAffinity))
            b.Vdbe.AOp[addr].P5 = (ushort)((b.Vdbe.AOp[addr].P5 & ~VdbeExecutor.ComparisonAffinityMask) | (int)comparisonAffinity);
    }

    internal static void EmitRowidStop(VdbeBuilder b, Opcode comparison, int rowidReg, int exitLabel, int boundReg)
        => ApplyComparisonAffinity(b, b.AddOp3(comparison, rowidReg, exitLabel, boundReg), Affinity.Numeric);

    internal static void EmitValueAffinity(VdbeBuilder b, int reg, Affinity comparisonAffinity)
    {
        if (ConvertsOperands(comparisonAffinity))
            b.AddOp4Str(Opcode.Affinity, reg, 1, 0, ((char)comparisonAffinity).ToString());
    }

    internal static Affinity SelectColumnAffinity(Select select, int column, CompileContext outer)
    {
        if (column >= select.Columns.Count || select.Columns[column].Expression is not { } result)
            return ResultAffinities.ColumnAffinity(select, column, outer.Schema, outer.VisibleCtes);
        Affinity own = ResultAffinities.ColumnAffinity(select, column, outer.Schema, outer.VisibleCtes);
        if (own != Affinity.None)
            return own;

        var scope = BuildSelectScope(select, outer);

        if (result.Kind == ExprKind.Column && ResolveAffinityColumn(result, scope) == null)
            return ExpressionAffinity(result, outer);
        return ExpressionAffinity(result, scope);
    }

    private static ColumnInfo? TriggerRowColumn(Expr expr, CompileContext ctx)
    {
        TableInfo? table = ctx.Schema?.TriggerTableInfo;
        if (table == null || (!SqlIdentifier.Equals(expr.TableName, "NEW") && !SqlIdentifier.Equals(expr.TableName, "OLD")))
            return null;
        int index = table.ColumnIndex(expr.Name ?? "");
        return index >= 0 ? table.Columns[index] : null;
    }

    private static ColumnInfo? ResolveAffinityColumn(Expr expr, CompileContext ctx)
    {
        if (TriggerRowColumn(expr, ctx) is { } rowColumn)
            return rowColumn;

        if (ctx.RowBaseReg >= 0 && ctx.RowTable != null &&
            ((expr.TableName == null && !ctx.RowRequiresQualifier) ||
             SqlIdentifier.Equals(expr.TableName, ctx.RowTableName)))
        {
            int index = ctx.RowTable.ColumnIndex(expr.Name ?? "");
            if (index >= 0)
                return ctx.RowTable.Columns[index];
        }

        return ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "").colInfo;
    }

    internal static Affinity CastAffinity(string? typeName)
        => string.IsNullOrWhiteSpace(typeName) ? Affinity.Numeric : DeclaredTypeAffinity(typeName);

    internal static bool IsAffinityTransparentFunction(Expr expr)
        => expr.Args is { Count: > 0 } &&
           (SqlIdentifier.Equals(expr.Name, "likely") ||
            SqlIdentifier.Equals(expr.Name, "unlikely") ||
            SqlIdentifier.Equals(expr.Name, "likelihood"));
}
