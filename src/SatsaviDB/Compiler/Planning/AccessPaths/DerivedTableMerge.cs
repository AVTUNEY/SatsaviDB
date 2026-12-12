using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class DerivedTableMerge
{
    private static readonly HashSet<string> ComparisonOperators =
        new(System.StringComparer.OrdinalIgnoreCase) { "=", "==", "<>", "!=", "<", "<=", ">", ">=", "IS", "IS NOT" };

    private const JoinType NullExtendingJoins = JoinType.Right | JoinType.Full;

    internal static bool MayBeNullExtended(Select select, FromItem item)
        => (item.Join & JoinType.Left) != 0 ||
           HasRightOrFullJoin(select);

    internal static bool HasRightOrFullJoin(Select select)
        => select.From.Exists(static source => (source.Join & NullExtendingJoins) != 0);

    internal static bool IsJoinedByEquality(Select select, string? alias)
        => ComparesWithOtherTable(select.Where, alias) ||
           select.From.Exists(item => ComparesWithOtherTable(item.JoinOn, alias));

    private static bool ComparesWithOtherTable(Expr? condition, string? alias)
    {
        if (condition is not { Kind: ExprKind.Binary, Args: { Count: 2 } sides })
            return false;
        if (SqlIdentifier.Equals(condition.Name, "AND"))
            return ComparesWithOtherTable(sides[0], alias) || ComparesWithOtherTable(sides[1], alias);
        if (condition.Name is not ("=" or "==") || sides[0].Kind != ExprKind.Column || sides[1].Kind != ExprKind.Column)
            return false;
        return SqlIdentifier.Equals(sides[0].TableName, alias) != SqlIdentifier.Equals(sides[1].TableName, alias);
    }

    internal static bool TryQualify(
        Select select, int position, TableInfo? table, ref Dictionary<string, Expr> outputs, ref Expr? where)
    {
        FromItem item = select.From[position];
        if (table == null || table.IsView || string.IsNullOrEmpty(item.Alias) || MayBeNullExtended(select, item))
            return false;

        FromItem source = item.SubSelect!.From[0];
        string sourceName = source.Alias ?? source.TableName!;
        var qualified = new Dictionary<string, Expr>(SqlIdentifier.Comparer);
        foreach (var (name, expression) in outputs)
        {
            if (Qualify(expression, sourceName, item.Alias, table) is not { } output)
                return false;
            qualified[name] = output;
        }

        if (where != null)
        {
            where = Qualify(where, sourceName, item.Alias, table);
            if (where == null)
                return false;
        }

        outputs = qualified;
        return true;
    }

    internal static void RenameSource(string? sourceName, string alias, Dictionary<string, Expr> outputs, Expr? where)
    {
        if (sourceName == null)
            return;
        foreach (Expr output in outputs.Values)
        {
            QueryOptimizer.RequalifyTableColumns(output, sourceName, sourceName, alias);
        }

        if (where != null)
            QueryOptimizer.RequalifyTableColumns(where, sourceName, sourceName, alias);
    }

    internal static void KeepComparisonCollation(Expr original, Expr merged)
    {
        bool compares = merged.Kind == ExprKind.Between ||
            (merged is { Kind: ExprKind.Binary, Name: { } name } && ComparisonOperators.Contains(name));
        if (!compares || original.Args![0].Kind != ExprKind.Column || merged.Args!.Exists(HasCollation))
            return;

        if (ExprCompiler.CollatedOperand(merged.Args[0]).Kind != ExprKind.Column &&
            merged.Args.Exists(static operand => ExprCompiler.CollatedOperand(operand).Kind is ExprKind.Column or ExprKind.Variable))
            merged.Args[0].Collation = "BINARY";
    }

    private static bool HasCollation(Expr expression)
        => expression.Collation != null || expression.Args?.Exists(HasCollation) == true;

    internal static bool KeepsNames(Dictionary<string, Expr> outputs)
    {
        foreach (var (name, expression) in outputs)
        {
            if (expression is not { Kind: ExprKind.Column, Collation: null } || !SqlIdentifier.Equals(expression.Name, name))
                return false;
        }

        return true;
    }

    internal static bool TurnsKeysIntoOrdinals(Select select, string? alias, Dictionary<string, Expr> outputs)
    {
        bool BecomesInteger(Expr key)
            => key is { Kind: ExprKind.Column, Name: { } name } &&
               (key.TableName == null || SqlIdentifier.Equals(key.TableName, alias)) &&
               outputs.TryGetValue(name, out Expr? output) && output.Kind == ExprKind.Lit_Int;

        return select.GroupBy?.Exists(BecomesInteger) == true ||
               select.OrderBy?.Exists(item => BecomesInteger(item.Expr)) == true;
    }

    internal static bool ReadsFromSubqueries(Select select)
        => select.Columns.Exists(static column => ContainsSubquery(column.Expression)) ||
           ContainsSubquery(select.Where) || ContainsSubquery(select.Having) ||
           select.From.Exists(static item => ContainsSubquery(item.JoinOn)) ||
           select.GroupBy?.Exists(ContainsSubquery) == true ||
           select.OrderBy?.Exists(static item => ContainsSubquery(item.Expr)) == true;

    internal static bool ContainsSubquery(Expr? expression)
        => expression != null &&
           (expression.SubSelect != null || ContainsSubquery(expression.LeftExpr) || ContainsSubquery(expression.Filter) ||
            expression.Args?.Exists(ContainsSubquery) == true);

    private static Expr? Qualify(Expr expression, string sourceName, string alias, TableInfo table)
    {
        if (expression.SubSelect != null || expression.Over != null)
            return null;

        Expr copy = expression.ShallowCopy();
        if (copy.Kind is ExprKind.Column or ExprKind.Rowid)
        {
            bool belongsToSource = copy.TableName == null
                ? copy.Kind == ExprKind.Rowid || table.ColumnIndex(copy.Name ?? "") >= 0 || CompileContext.IsRowidName(copy.Name)
                : SqlIdentifier.Equals(copy.TableName, sourceName);
            if (!belongsToSource)
                return null;
            copy.TableName = alias;
            copy.SchemaName = null;
            return copy;
        }

        if (copy.Args != null)
        {
            var arguments = new List<Expr>(copy.Args.Count);
            foreach (Expr argument in copy.Args)
            {
                if (Qualify(argument, sourceName, alias, table) is not { } rewritten)
                    return null;
                arguments.Add(rewritten);
            }

            copy.Args = arguments;
        }

        if (copy.LeftExpr != null && (copy.LeftExpr = Qualify(copy.LeftExpr, sourceName, alias, table)) == null)
            return null;
        if (copy.Filter != null && (copy.Filter = Qualify(copy.Filter, sourceName, alias, table)) == null)
            return null;
        return copy;
    }
}
