using System;
using System.Collections.Generic;
using System.Text;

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

        var columns = ExpandSplitResultColumns(select, schema);
        if (columns == null)
            return;

        var refs = new WindowSplitColumnRefs(select, schema);
        foreach (var column in columns)
        {
            if (!refs.CollectFrom(column.Expression, allowResultAliases: false, columns))
                return;
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
            {
                if (!refs.CollectFrom(item.Expr, allowResultAliases: true, columns))
                    return;
            }
        }

        var windowNames = new Dictionary<Expr, string>(ReferenceEqualityComparer.Instance);
        Select inner = BuildFirstWindowLevel(select, refs, groups[0], windowNames);
        for (int g = 1; g < groups.Count; g++)
            inner = BuildNextWindowLevel(inner, g, refs, groups[g], windowNames);

        var rewriter = new WindowSplitRewriter(refs, windowNames);
        var finalColumns = new List<ResultColumn>(columns.Count);
        foreach (var column in columns)
        {
            string? alias = column.Alias;
            if (alias == null && column.Expression is { Kind: ExprKind.Column } plain)
                alias = plain.Name;
            finalColumns.Add(new ResultColumn
            {
                Expression = rewriter.Rewrite(column.Expression!),
                Alias = alias,
                SourceName = column.SourceName,
            });
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                item.Expr = rewriter.Rewrite(item.Expr);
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
                    string.Equals(StatementSerializer.ExprToSql(column.Expression), key, StringComparison.OrdinalIgnoreCase))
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
        var named = new Dictionary<string, WindowSpec>(StringComparer.OrdinalIgnoreCase);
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
        var byKey = new Dictionary<string, List<Expr>>(StringComparer.OrdinalIgnoreCase);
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
                    .Append(item.NullsLast ? " NULLS LAST," : ",");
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

    private static List<ResultColumn>? ExpandSplitResultColumns(Select select, DatabaseSchema schema)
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
                if (qualifier != null && !string.Equals(sourceName, qualifier, StringComparison.OrdinalIgnoreCase))
                    continue;
                var names = DerivedTableColumns.SourceColumns(item, schema, select.Ctes);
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

    private static Select BuildFirstWindowLevel(Select select, WindowSplitColumnRefs refs, List<Expr> group,
        Dictionary<Expr, string> windowNames)
    {
        var level = new Select
        {
            From = select.From,
            Where = select.Where,
            Ctes = select.Ctes,
        };
        for (int i = 0; i < refs.Count; i++)
            level.Columns.Add(new ResultColumn { Expression = refs.Source(i), Alias = SplitColumnPrefix + i });
        foreach (var function in group)
            AddWindowColumn(level, function, function, windowNames);
        return level;
    }

    private static Select BuildNextWindowLevel(Select inner, int levelIndex, WindowSplitColumnRefs refs,
        List<Expr> group, Dictionary<Expr, string> windowNames)
    {
        var level = new Select
        {
            From = [new FromItem { SubSelect = inner, Alias = SplitSourcePrefix + levelIndex }],
        };
        for (int i = 0; i < refs.Count; i++)
            level.Columns.Add(SplitColumnRef(SplitColumnPrefix + i));
        foreach (var name in windowNames.Values)
            level.Columns.Add(SplitColumnRef(name));

        var rewriter = new WindowSplitRewriter(refs, windowNames);
        foreach (var function in group)
            AddWindowColumn(level, function, rewriter.Rewrite(function), windowNames);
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

    private sealed class WindowSplitColumnRefs
    {
        private readonly Select _select;
        private readonly DatabaseSchema _schema;
        private readonly List<List<string>?> _sourceColumns = new();
        private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<Expr> _sources = new();

        internal WindowSplitColumnRefs(Select select, DatabaseSchema schema)
        {
            _select = select;
            _schema = schema;
            foreach (var item in select.From)
                _sourceColumns.Add(DerivedTableColumns.SourceColumns(item, schema, select.Ctes));
        }

        internal int Count => _sources.Count;

        internal Expr Source(int slot) => _sources[slot];

        internal bool TryGetSlot(Expr expr, out int slot)
        {
            slot = -1;
            return TryKey(expr, out string key) && _slots.TryGetValue(key, out slot);
        }

        internal bool CollectFrom(Expr? expr, bool allowResultAliases, List<ResultColumn> columns)
        {
            if (expr == null)
                return true;
            if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
            {
                if (allowResultAliases && expr.Kind == ExprKind.Column && expr.TableName == null &&
                    IsResultAlias(expr.Name, columns))
                    return true;
                if (!TryKey(expr, out string key))
                    return false;
                if (!_slots.ContainsKey(key))
                {
                    _slots[key] = _sources.Count;
                    _sources.Add(expr);
                }
                return true;
            }

            if (expr.Args != null)
            {
                foreach (var arg in expr.Args)
                {
                    if (!CollectFrom(arg, false, columns))
                        return false;
                }
            }

            if (!CollectFrom(expr.LeftExpr, false, columns) || !CollectFrom(expr.Filter, false, columns))
                return false;
            var over = expr.Over;
            if (over == null)
                return true;
            if (over.PartitionBy != null)
            {
                foreach (var part in over.PartitionBy)
                {
                    if (!CollectFrom(part, false, columns))
                        return false;
                }
            }

            if (over.OrderBy != null)
            {
                foreach (var item in over.OrderBy)
                {
                    if (!CollectFrom(item.Expr, false, columns))
                        return false;
                }
            }

            return CollectFrom(over.FrameStartOffset, false, columns) && CollectFrom(over.FrameEndOffset, false, columns);
        }

        private static bool IsResultAlias(string? name, List<ResultColumn> columns)
        {
            foreach (var column in columns)
            {
                if (column.Alias != null && string.Equals(column.Alias, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private bool TryKey(Expr expr, out string key)
        {
            key = "";
            string name = expr.Kind == ExprKind.Rowid ? "rowid" : expr.Name ?? "";
            int found = -1;
            for (int i = 0; i < _select.From.Count; i++)
            {
                var item = _select.From[i];
                if (expr.TableName != null &&
                    !string.Equals(expr.TableName, item.Alias ?? item.TableName ?? item.FuncName,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!SourceHasColumn(i, name))
                    continue;
                if (found >= 0)
                    return false;
                found = i;
            }

            if (found < 0)
                return false;
            key = found + "." + name;
            return true;
        }

        private bool SourceHasColumn(int index, string name)
        {
            var columns = _sourceColumns[index];
            if (columns != null)
            {
                foreach (var column in columns)
                {
                    if (string.Equals(column, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            var item = _select.From[index];
            bool isRowidName = name.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase);
            return isRowidName && item.TableName != null && item.SubSelect == null &&
                   _schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsView: false, WithoutRowid: false };
        }
    }

    private sealed class WindowSplitRewriter
    {
        private readonly WindowSplitColumnRefs _refs;
        private readonly Dictionary<Expr, string> _windowNames;

        internal WindowSplitRewriter(WindowSplitColumnRefs refs, Dictionary<Expr, string> windowNames)
        {
            _refs = refs;
            _windowNames = windowNames;
        }

        internal Expr Rewrite(Expr expr)
        {
            if (_windowNames.TryGetValue(expr, out string? windowName))
                return new Expr { Kind = ExprKind.Column, Name = windowName };
            if (expr.Kind is ExprKind.Column or ExprKind.Rowid && _refs.TryGetSlot(expr, out int slot))
                return new Expr { Kind = ExprKind.Column, Name = SplitColumnPrefix + slot, Collation = expr.Collation };

            var copy = (Expr)CloneShallow(expr);
            if (expr.Args != null)
            {
                copy.Args = new List<Expr>(expr.Args.Count);
                foreach (var arg in expr.Args)
                    copy.Args.Add(Rewrite(arg));
            }

            if (expr.LeftExpr != null)
                copy.LeftExpr = Rewrite(expr.LeftExpr);
            if (expr.Filter != null)
                copy.Filter = Rewrite(expr.Filter);
            if (expr.Over != null)
                copy.Over = RewriteSpec(expr.Over);
            return copy;
        }

        private WindowSpec RewriteSpec(WindowSpec spec)
        {
            var copy = new WindowSpec
            {
                FrameType = spec.FrameType,
                FrameStart = spec.FrameStart,
                FrameEnd = spec.FrameEnd,
                FrameStartOffset = spec.FrameStartOffset == null ? null : Rewrite(spec.FrameStartOffset),
                FrameEndOffset = spec.FrameEndOffset == null ? null : Rewrite(spec.FrameEndOffset),
            };
            if (spec.PartitionBy != null)
            {
                copy.PartitionBy = new List<Expr>(spec.PartitionBy.Count);
                foreach (var part in spec.PartitionBy)
                    copy.PartitionBy.Add(Rewrite(part));
            }

            if (spec.OrderBy != null)
            {
                copy.OrderBy = new List<OrderByItem>(spec.OrderBy.Count);
                foreach (var item in spec.OrderBy)
                    copy.OrderBy.Add(new OrderByItem { Expr = Rewrite(item.Expr), Desc = item.Desc, NullsLast = item.NullsLast });
            }

            return copy;
        }

        private static Expr CloneShallow(Expr expr) => new()
        {
            Kind = expr.Kind,
            Name = expr.Name,
            TableName = expr.TableName,
            SchemaName = expr.SchemaName,
            IntVal = expr.IntVal,
            FloatVal = expr.FloatVal,
            StrVal = expr.StrVal,
            Args = expr.Args,
            SubSelect = expr.SubSelect,
            CastType = expr.CastType,
            Negated = expr.Negated,
            Distinct = expr.Distinct,
            Collation = expr.Collation,
            VarNumber = expr.VarNumber,
            VarName = expr.VarName,
            Over = expr.Over,
            Filter = expr.Filter,
            RaiseHow = expr.RaiseHow,
            LeftExpr = expr.LeftExpr,
            Alias = expr.Alias,
            DoubleQuoted = expr.DoubleQuoted,
            ComparisonAffinity = expr.ComparisonAffinity,
        };
    }
}
