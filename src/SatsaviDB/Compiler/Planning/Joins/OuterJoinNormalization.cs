using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class OuterJoinNormalization
{
    private const string SourcePrefix = "__joined";

    public static void Apply(Select select, DatabaseSchema schema)
    {
        int i = 1;
        while (i < select.From.Count)
        {
            JoinType join = select.From[i].Join;
            bool isFull = (join & JoinType.Full) != 0;
            if (!isFull && (join & JoinType.Right) == 0)
            {
                i++;
                continue;
            }

            ExpandStars(select, schema);
            if (i > 1)
            {
                MoveIntoDerivedTable(select, i, schema);
                i = 1;
            }

            if (!isFull)
                SwapFirstTwo(select);
            else if (!OnlyProjectsTheJoin(select))
            {
                MoveIntoDerivedTable(select, 2, schema);
                continue;
            }
            i++;
        }
    }

    private static bool OnlyProjectsTheJoin(Select select)
        => select.From.Count == 2 && select.Where == null && !select.Distinct && select.GroupBy is not { Count: > 0 } &&
           select.Having == null && select.OrderBy is not { Count: > 0 } && select.Limit == null && select.Offset == null &&
           !select.Columns.Exists(static column =>
               SqlCompilerUtilities.ContainsAggCall(column.Expression) || PhysicalSelectCompiler.HasWindowFunc(column.Expression));

    private static void SwapFirstTwo(Select select)
    {
        FromItem first = select.From[0].ShallowCopy();
        FromItem second = select.From[1].ShallowCopy();
        first.JoinOn = second.JoinOn;
        first.Join = (second.Join & ~JoinType.Right) | JoinType.Left;
        second.JoinOn = null;
        second.Join = JoinType.None;
        select.From[0] = second;
        select.From[1] = first;
    }

    internal static void MoveIntoDerivedTable(Select select, int count, DatabaseSchema schema)
    {
        var lifted = new bool[select.From.Count];
        for (int i = 0; i < count; i++)
            lifted[i] = true;
        string alias = SourcePrefix + count;
        while (select.From.Exists(item => SqlIdentifier.Equals(item.Alias, alias)))
            alias += "_";
        var lifter = new SourceColumnLifter(select.From, schema, select.Ctes, lifted, alias + "_c");
        if (!Collect(select, count, lifter))
            throw new SatsaviException("this combination of outer joins and subqueries is not supported");

        var inner = new Select { From = select.From.GetRange(0, count) };
        for (int i = 0; i < lifter.Count; i++)
            inner.Columns.Add(new ResultColumn { Expression = lifter.Source(i), Alias = lifter.SlotName(i) });
        if (lifter.Count == 0)
            inner.Columns.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 }, Alias = alias });

        Rewrite(select, count, lifter);
        select.From.RemoveRange(0, count);
        select.From.Insert(0, new FromItem { SubSelect = inner, Alias = alias });
    }

    private static bool Collect(Select select, int count, SourceColumnLifter lifter)
    {
        bool Reads(Expr? expr) => lifter.Collect(expr, requireResolved: false);

        var aliases = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (ResultColumn column in select.Columns)
        {
            if (column.Alias != null)
                aliases.Add(column.Alias);
        }

        return select.Columns.TrueForAll(column => Reads(column.Expression)) &&
               Reads(select.Where) && Reads(select.Having) &&
               select.GroupBy?.TrueForAll(Reads) != false &&
               select.OrderBy?.TrueForAll(item => lifter.Collect(item.Expr, requireResolved: false, aliases)) != false &&
               select.From.GetRange(count, select.From.Count - count).TrueForAll(
                   item => Reads(item.JoinOn) && item.FuncArgs?.TrueForAll(Reads) != false);
    }

    private static void Rewrite(Select select, int count, SourceColumnLifter lifter)
    {
        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression == null)
                continue;
            if (column.Alias == null && column.Expression.Kind == ExprKind.Column)
                column.Alias = column.Expression.Name;
            column.Expression = lifter.Rewrite(column.Expression);
        }

        select.Where = lifter.RewriteOptional(select.Where);
        select.Having = lifter.RewriteOptional(select.Having);
        select.GroupBy = select.GroupBy?.ConvertAll(expr => lifter.Rewrite(expr));
        foreach (OrderByItem item in select.OrderBy ?? [])
            item.Expr = lifter.Rewrite(item.Expr);
        for (int i = count; i < select.From.Count; i++)
        {
            FromItem item = select.From[i];
            item.JoinOn = lifter.RewriteOptional(item.JoinOn);
            item.FuncArgs = item.FuncArgs?.ConvertAll(expr => lifter.Rewrite(expr));
        }
    }

    private static void ExpandStars(Select select, DatabaseSchema schema)
    {
        if (!PhysicalSelectCompiler.HasStarColumn(select.Columns))
            return;
        List<ResultColumn> expanded = PhysicalSelectCompiler.ExpandStarColumns(select, schema, select.Ctes)
            ?? throw new SatsaviException("SELECT * over this outer join is not supported");
        foreach (ResultColumn column in expanded)
            column.Alias ??= column.Expression?.Kind == ExprKind.Column ? column.Expression.Name : null;
        select.Columns = expanded;
    }
}
