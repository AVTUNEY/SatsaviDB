using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class JoinPredicatePlacement
{
    internal static void Apply(Select select, DatabaseSchema schema)
    {
        if (select.Where == null || select.From.Count < 2 ||
            select.From.Exists(static item => (item.Join & (JoinType.Right | JoinType.Full)) != 0))
            return;

        List<string?> names = select.From.ConvertAll(static item => item.Alias ?? item.TableName ?? item.FuncName);
        var remaining = new List<Expr>();
        foreach (Expr term in Conjuncts(select.Where))
        {
            int position = LastTableRead(term, names);
            if (position < 1 || !CanMoveInto(select.From[position], term, names[position]!, schema))
            {
                remaining.Add(term);
                continue;
            }

            FromItem item = select.From[position];
            item.JoinOn = item.JoinOn == null ? term : And(item.JoinOn, term);
        }

        select.Where = remaining.Count == 0 ? null : remaining.Aggregate(And);
    }

    private static bool CanMoveInto(FromItem item, Expr term, string name, DatabaseSchema schema)
    {
        if ((item.Join & JoinType.Left) != 0 || item.FuncName != null)
            return false;
        TableInfo? table = item.TableName == null ? null : schema.FindTable(item.TableName, item.SchemaName ?? "main");
        return table is not ({ IsFts5: true } or { IsRTree: true } or { IsFts5Vocab: true }) && NarrowsSource(term, name);
    }

    private static bool NarrowsSource(Expr term, string name)
    {
        if (term.Args == null || term.Negated)
            return false;
        bool namesColumn = term.Args.Exists(
            side => side.Kind is ExprKind.Column or ExprKind.Rowid && SqlIdentifier.Equals(side.TableName, name));
        return namesColumn && (term.Kind is ExprKind.In_List or ExprKind.Between or ExprKind.IsNull or ExprKind.Like ||
                               term.Kind == ExprKind.Binary && term.Name is "=" or "IS" or "<" or "<=" or ">" or ">=");
    }

    private static int LastTableRead(Expr? expression, List<string?> names)
    {
        const int cannotMove = int.MinValue;
        if (expression == null)
            return -1;
        if (expression.SubSelect != null || expression.Over != null || expression.Kind is ExprKind.Function or ExprKind.Raise or ExprKind.Star)
            return cannotMove;
        if (expression.Kind is ExprKind.Column or ExprKind.Rowid)
        {
            int position = names.FindIndex(name => SqlIdentifier.Equals(name, expression.TableName));
            return position >= 0 && names.FindLastIndex(name => SqlIdentifier.Equals(name, expression.TableName)) == position
                ? position
                : cannotMove;
        }

        int last = LastTableRead(expression.LeftExpr, names);
        foreach (Expr part in expression.Args ?? [])
        {
            int position = LastTableRead(part, names);
            if (position == cannotMove || last == cannotMove)
                return cannotMove;
            last = Math.Max(last, position);
        }

        return last;
    }

    private static IEnumerable<Expr> Conjuncts(Expr condition)
        => condition.Kind == ExprKind.Binary && SqlIdentifier.Equals(condition.Name, "AND") && condition.Args?.Count == 2
            ? Conjuncts(condition.Args[0]).Concat(Conjuncts(condition.Args[1]))
            : [condition];

    private static Expr And(Expr left, Expr right)
        => new() { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { left, right } };
}
