using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static class CoveredResidualEmitter
    {
        public static bool TryEmit(
            IReadOnlyList<WhereTerm> terms,
            IndexInfo index,
            TableInfo table,
            int indexCursor,
            VdbeBuilder b,
            int falseLabel)
        {
            if (terms.Count == 0)
                return false;

            foreach (var term in terms)
            {
                if (term.Op is not ("=" or "==") ||
                    term.ExprSql != null ||
                    term.ValueExpr.Kind != ExprKind.Lit_String ||
                    term.ValueExpr.Collation != null)
                {
                    return false;
                }

                var column = table.FindColumn(term.ColName);
                if (column == null || column.Collation != null)
                    return false;

                int indexColumn = CoveringIndexAnalyzer.FindIndexColumn(index, column.Name);
                if (indexColumn < 0)
                    return false;

                b.AddOp4(Opcode.IndexColumnStringNe, indexCursor, falseLabel, indexColumn,
                    new P4Union { Blob = Encoding.UTF8.GetBytes(term.ValueExpr.StrVal ?? "") }, P4Type.Blob);
            }

            return true;
        }
    }
}
