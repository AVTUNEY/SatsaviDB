using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private const string SplitColumnPrefix = "__window_c";
    private const string SplitWindowPrefix = "__window_w";
    private const string SplitSourcePrefix = "__window_s";

    internal static void SplitWindowSpecs(Select select, DatabaseSchema schema)
    {
        if (select.Prior != null || select.CompoundOp != CompoundOp.None || select.From.Count == 0 ||
            select.GroupBy is { Count: > 0 } || select.Having != null || select.WithTies)
            return;

        ResolveSplitWindowNames(select);
        var groups = GroupWindowFunctionsBySpec(select);
        if (groups.Count == 0 || !NeedsWindowSplit(select, groups.Count) || !CanSplitWindowSpecs(select))
            return;

        var columns = ExpandStarColumns(select, schema, select.Ctes);
        if (columns == null)
            return;

        var lifted = new bool[select.From.Count];
        Array.Fill(lifted, true);
        var refs = new SourceColumnLifter(select.From, schema, select.Ctes, lifted, SplitColumnPrefix);
        foreach (var column in columns)
        {
            if (!refs.Collect(column.Expression, requireResolved: true))
                return;
        }

        if (select.OrderBy != null)
        {
            var aliases = new HashSet<string>(SqlIdentifier.Comparer);
            foreach (var column in columns)
            {
                if (column.Alias != null)
                    aliases.Add(column.Alias);
            }

            foreach (var item in select.OrderBy)
            {
                if (!refs.Collect(item.Expr, requireResolved: true, aliases))
                    return;
            }
        }

        var windowNames = new Dictionary<Expr, string>(ReferenceEqualityComparer.Instance);
        Select inner = BuildFirstWindowLevel(select, refs, groups[0], windowNames);
        for (int g = 1; g < groups.Count; g++)
            inner = BuildNextWindowLevel(inner, g, refs, groups[g], windowNames);

        var finalColumns = new List<ResultColumn>(columns.Count);
        foreach (var column in columns)
        {
            string? alias = column.Alias;
            if (alias == null && column.Expression is { Kind: ExprKind.Column } plain)
                alias = plain.Name;
            finalColumns.Add(new ResultColumn
            {
                Expression = refs.Rewrite(column.Expression!, windowNames),
                Alias = alias,
                SourceName = column.SourceName,
            });
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                item.Expr = refs.Rewrite(item.Expr, windowNames);
        }

        select.Columns = finalColumns;
        select.From = [new FromItem { SubSelect = inner, Alias = SplitSourcePrefix + groups.Count }];
        select.Where = null;
        select.WindowDefs = null;
        select.Ctes = null;
    }

    private static bool NeedsWindowSplit(Select select, int groupCount)
    {
        if (groupCount > 1 || select.Distinct)
            return true;
        foreach (var column in select.Columns)
        {
            if (HasWindowFunc(column.Expression) && HasColumnOutsideWindow(column.Expression))
                return true;
        }

        if (select.OrderBy == null)
            return false;
        foreach (var item in select.OrderBy)
        {
            if (!HasWindowFunc(item.Expr))
                continue;
            string key = StatementSerializer.ExprToSql(item.Expr);
            bool matchesResult = false;
            foreach (var column in select.Columns)
            {
                if (column.Expression != null &&
                    SqlIdentifier.Equals(StatementSerializer.ExprToSql(column.Expression), key))
                {
                    matchesResult = true;
                    break;
                }
            }

            if (!matchesResult || HasColumnOutsideWindow(item.Expr))
                return true;
        }

        return false;
    }

    private static bool HasColumnOutsideWindow(Expr? expr)
    {
        if (expr == null || expr.Over != null)
            return false;
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
            return true;
        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (HasColumnOutsideWindow(arg))
                    return true;
            }
        }

        return HasColumnOutsideWindow(expr.LeftExpr);
    }

    private static void ResolveSplitWindowNames(Select select)
    {
        if (select.WindowDefs is not { Count: > 0 })
            return;
        var named = new Dictionary<string, WindowSpec>(SqlIdentifier.Comparer);
        foreach (var (name, spec) in select.WindowDefs)
            named[name] = spec;
        foreach (var column in select.Columns)
            ResolveWindowNames(column.Expression, named);
        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                ResolveWindowNames(item.Expr, named);
        }
    }

    private static List<List<Expr>> GroupWindowFunctionsBySpec(Select select)
    {
        var functions = new List<Expr>();
        foreach (var column in select.Columns)
            CollectWindowFuncExprs(column.Expression, functions);
        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                CollectWindowFuncExprs(item.Expr, functions);
        }

        var groups = new List<List<Expr>>();
        var byKey = new Dictionary<string, List<Expr>>(SqlIdentifier.Comparer);
        foreach (var function in functions)
        {
            string key = WindowPartitionAndOrderKey(function.Over!);
            if (!byKey.TryGetValue(key, out var group))
            {
                group = new List<Expr>();
                byKey[key] = group;
                groups.Add(group);
            }
            group.Add(function);
        }

        groups.Reverse();
        return groups;
    }

    private static string WindowPartitionAndOrderKey(WindowSpec spec)
    {
        var text = new StringBuilder();
        if (spec.PartitionBy != null)
        {
            foreach (var expr in spec.PartitionBy)
                text.Append(StatementSerializer.ExprToSql(expr)).Append(',');
        }
        text.Append('|');
        if (spec.OrderBy != null)
        {
            foreach (var item in spec.OrderBy)
            {
                text.Append(StatementSerializer.ExprToSql(item.Expr))
                    .Append(item.Desc ? " DESC" : "")
                    .Append(item.ReversesNulls ? " NULLS REVERSED," : ",");
            }
        }
        return text.ToString();
    }

    private static bool CanSplitWindowSpecs(Select select)
    {
        foreach (var column in select.Columns)
        {
            if (column.Expression != null &&
                (SqlCompilerUtilities.ContainsAggCall(column.Expression) || ContainsSubquery(column.Expression)))
                return false;
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
            {
                if (SqlCompilerUtilities.ContainsAggCall(item.Expr) || ContainsSubquery(item.Expr))
                    return false;
            }
        }

        return select.Limit == null || !ContainsSubquery(select.Limit);
    }

    private static bool ContainsSubquery(Expr? expr)
    {
        if (expr == null)
            return false;
        if (expr.SubSelect != null)
            return true;
        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ContainsSubquery(arg))
                    return true;
            }
        }

        if (ContainsSubquery(expr.LeftExpr) || ContainsSubquery(expr.Filter))
            return true;
        var over = expr.Over;
        if (over == null)
            return false;
        if (over.PartitionBy != null)
        {
            foreach (var part in over.PartitionBy)
            {
                if (ContainsSubquery(part))
                    return true;
            }
        }

        if (over.OrderBy != null)
        {
            foreach (var item in over.OrderBy)
            {
                if (ContainsSubquery(item.Expr))
                    return true;
            }
        }

        return ContainsSubquery(over.FrameStartOffset) || ContainsSubquery(over.FrameEndOffset);
    }

    internal static bool HasStarColumn(List<ResultColumn> columns)
        => columns.Exists(static column => column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star);

    internal static List<ResultColumn>? ExpandStarColumns(
        Select select, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
    {
        var columns = new List<ResultColumn>(select.Columns.Count);
        foreach (var column in select.Columns)
        {
            bool isStar = column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;
            if (!isStar)
            {
                if (column.Expression == null)
                    return null;
                columns.Add(column);
                continue;
            }

            string? qualifier = column.TableStar ?? column.Expression?.TableName;
            bool matched = false;
            foreach (var item in select.From)
            {
                string? sourceName = item.Alias ?? item.TableName ?? item.FuncName;
                if (qualifier != null && !SqlIdentifier.Equals(sourceName, qualifier))
                    continue;
                var names = DerivedTableColumns.SourceColumns(item, schema, ctes);
                if (names == null || sourceName == null)
                    return null;
                foreach (var name in names)
                {
                    columns.Add(new ResultColumn
                    {
                        Expression = new Expr { Kind = ExprKind.Column, TableName = sourceName, Name = name },
                    });
                }
                matched = true;
            }

            if (!matched)
                return null;
        }

        return columns;
    }

    private static Select BuildFirstWindowLevel(Select select, SourceColumnLifter refs, List<Expr> group,
        Dictionary<Expr, string> windowNames)
    {
        var level = new Select
        {
            From = select.From,
            Where = select.Where,
            Ctes = select.Ctes,
        };
        for (int i = 0; i < refs.Count; i++)
            level.Columns.Add(new ResultColumn { Expression = refs.Source(i), Alias = refs.SlotName(i) });
        foreach (var function in group)
            AddWindowColumn(level, function, function, windowNames);
        return level;
    }

    private static Select BuildNextWindowLevel(Select inner, int levelIndex, SourceColumnLifter refs,
        List<Expr> group, Dictionary<Expr, string> windowNames)
    {
        var level = new Select
        {
            From = [new FromItem { SubSelect = inner, Alias = SplitSourcePrefix + levelIndex }],
        };
        for (int i = 0; i < refs.Count; i++)
            level.Columns.Add(SplitColumnRef(refs.SlotName(i)));
        foreach (var name in windowNames.Values)
            level.Columns.Add(SplitColumnRef(name));

        foreach (var function in group)
            AddWindowColumn(level, function, refs.Rewrite(function, windowNames), windowNames);
        return level;
    }

    private static ResultColumn SplitColumnRef(string name)
        => new() { Expression = new Expr { Kind = ExprKind.Column, Name = name }, Alias = name };

    private static void AddWindowColumn(Select level, Expr original, Expr computed, Dictionary<Expr, string> windowNames)
    {
        string name = SplitWindowPrefix + windowNames.Count;
        level.Columns.Add(new ResultColumn { Expression = computed, Alias = name });
        windowNames[original] = name;
    }
}
