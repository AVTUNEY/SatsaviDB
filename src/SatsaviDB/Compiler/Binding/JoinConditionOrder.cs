using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class JoinConditionOrder
{
    internal static void Check(Select select, DatabaseSchema schema)
    {
        for (int i = 1; i < select.From.Count; i++)
        {
            FromItem item = select.From[i];
            bool belongsToOuterJoin = (item.Join & (JoinType.Left | JoinType.Right | JoinType.Full)) != 0 ||
                select.From.FindIndex(i + 1, static later => (later.Join & (JoinType.Right | JoinType.Full)) != 0) >= 0;
            if (belongsToOuterJoin && item.JoinOn != null && ReadsLaterTable(item.JoinOn, select, i, schema))
                throw new SatsaviException("ON clause references tables to its right");
        }
    }

    private static bool ReadsLaterTable(Expr expr, Select select, int position, DatabaseSchema schema)
    {
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
            return expr.TableName != null && select.From.FindIndex(
                item => SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, expr.TableName)) > position;
        return (expr.LeftExpr != null && ReadsLaterTable(expr.LeftExpr, select, position, schema)) ||
               expr.Args?.Exists(part => ReadsLaterTable(part, select, position, schema)) == true ||
               (expr.SubSelect != null && CorrelatedReferences.Find(expr.SubSelect, schema, select.Ctes)?
                   .Exists(reference => ReadsLaterTable(reference, select, position, schema)) == true);
    }
}
