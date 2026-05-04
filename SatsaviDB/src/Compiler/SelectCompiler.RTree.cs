using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static void EmitRTreeFilterIfNeeded(
        int cursor,
        Dictionary<int, (TableInfo ti, string alias)> rTreeCursors,
        Expr? where,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (!rTreeCursors.TryGetValue(cursor, out var entry)) return;
        var (ti, alias) = entry;
        var bounds = ExtractRTreeBounds(where, ti, alias);
        if (bounds.Count == 0) return;

        int numDims = ti.RTreeIndex?.NumDimensions ?? ((ti.Columns.Count - 1) / 2);
        if (numDims <= 0) return;

        int firstReg = ctx.AllocTemp(numDims * 2);
        for (int d = 0; d < numDims; d++)
        {
            double minVal = double.NegativeInfinity;
            double maxVal = double.PositiveInfinity;
            if (bounds.TryGetValue(d, out var bd))
            {
                if (bd.min.HasValue) minVal = bd.min.Value;
                if (bd.max.HasValue) maxVal = bd.max.Value;
            }
            b.AddOpReal(firstReg + d * 2, minVal);
            b.AddOpReal(firstReg + d * 2 + 1, maxVal);
        }
        b.AddOp3(Opcode.RTreeFilter, cursor, numDims, firstReg);
    }

    private static Dictionary<int, (double? min, double? max)> ExtractRTreeBounds(
        Expr? where, TableInfo ti, string alias)
    {
        var result = new Dictionary<int, (double? min, double? max)>();
        if (where == null || ti.Columns.Count < 3) return result;

        var terms = CollectWhereTerms(where);
        foreach (var term in terms)
        {
            string op = term.Op;
            if (op != "<" && op != "<=" && op != ">" && op != ">=" && op != "=") continue;
            if (term.TableAlias.Length > 0 && !string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                continue;

            var ve = term.ValueExpr;
            double? literal = null;
            if (ve != null)
            {
                if (ve.Kind == ExprKind.Lit_Int) literal = ve.IntVal;
                else if (ve.Kind == ExprKind.Lit_Float) literal = ve.FloatVal;
                else if (ve.Kind == ExprKind.Lit_String && double.TryParse(ve.StrVal,
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out double pd)) literal = pd;
            }
            if (literal == null) continue;

            int colIdx = ti.Columns.FindIndex(c => string.Equals(c.Name, term.ColName, StringComparison.OrdinalIgnoreCase));
            if (colIdx <= 0) continue;

            int dim = (colIdx - 1) / 2;
            int minOrMax = (colIdx - 1) % 2;
            if (!result.TryGetValue(dim, out var bd)) bd = (null, null);

            string effectiveOp = term.Reversed ? FlipOp(op) : op;
            double val = literal.Value;

            if (minOrMax == 0)
            {
                if (effectiveOp == ">=" || effectiveOp == ">") bd = (val, bd.max);
                else if (effectiveOp == "<=" || effectiveOp == "<") bd = (bd.min, val);
                else if (effectiveOp == "=") bd = (val, val);
            }
            else
            {
                if (effectiveOp == "<=" || effectiveOp == "<") bd = (bd.min, val);
                else if (effectiveOp == ">=" || effectiveOp == ">") bd = (val, bd.max);
                else if (effectiveOp == "=") bd = (val, val);
            }
            result[dim] = bd;
        }
        return result;
    }

    private static string FlipOp(string op) => QueryPlanningHelpers.FlipOp(op);
}
