using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal sealed class SourceColumnLifter
{
    private const int Unresolved = -1;
    private const int Ambiguous = -2;

    private readonly IReadOnlyList<FromItem> _from;
    private readonly DatabaseSchema _schema;
    private readonly bool[] _lifted;
    private readonly string _prefix;
    private readonly List<List<string>?> _sourceColumns = new();
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Expr> _sources = new();

    internal SourceColumnLifter(IReadOnlyList<FromItem> from, DatabaseSchema schema,
        IReadOnlyList<CteDefinition>? ctes, bool[] lifted, string prefix)
    {
        _from = from;
        _schema = schema;
        _lifted = lifted;
        _prefix = prefix;
        foreach (var item in from)
            _sourceColumns.Add(DerivedTableColumns.SourceColumns(item, schema, ctes));
    }

    internal int Count => _sources.Count;

    internal Expr Source(int slot) => _sources[slot];

    internal string SlotName(int slot) => _prefix + slot;

    internal bool Collect(Expr? expr, bool requireResolved, ICollection<string>? resultAliases = null)
    {
        if (expr == null)
            return true;
        if (expr.SubSelect != null)
            return false;
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
        {
            if (resultAliases != null && expr.Kind == ExprKind.Column && expr.TableName == null &&
                expr.Name != null && resultAliases.Contains(expr.Name))
                return true;
            int source = Resolve(expr, out string name);
            if (source == Ambiguous)
                return false;
            if (source == Unresolved)
                return !requireResolved;
            if (!_lifted[source])
                return true;
            string key = source + "." + name;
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
                if (!Collect(arg, requireResolved))
                    return false;
            }
        }

        if (!Collect(expr.LeftExpr, requireResolved) || !Collect(expr.Filter, requireResolved))
            return false;
        var over = expr.Over;
        if (over == null)
            return true;
        if (over.PartitionBy != null)
        {
            foreach (var part in over.PartitionBy)
            {
                if (!Collect(part, requireResolved))
                    return false;
            }
        }

        if (over.OrderBy != null)
        {
            foreach (var item in over.OrderBy)
            {
                if (!Collect(item.Expr, requireResolved))
                    return false;
            }
        }

        return Collect(over.FrameStartOffset, requireResolved) && Collect(over.FrameEndOffset, requireResolved);
    }

    internal Expr Rewrite(Expr expr, IReadOnlyDictionary<Expr, string>? replacements = null)
    {
        if (replacements != null && replacements.TryGetValue(expr, out string? replacement))
            return new Expr { Kind = ExprKind.Column, Name = replacement };
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid && TryGetSlot(expr, out int slot))
            return new Expr { Kind = ExprKind.Column, Name = SlotName(slot), Collation = expr.Collation };

        var copy = CloneShallow(expr);
        if (expr.Args != null)
        {
            copy.Args = new List<Expr>(expr.Args.Count);
            foreach (var arg in expr.Args)
                copy.Args.Add(Rewrite(arg, replacements));
        }

        if (expr.LeftExpr != null)
            copy.LeftExpr = Rewrite(expr.LeftExpr, replacements);
        if (expr.Filter != null)
            copy.Filter = Rewrite(expr.Filter, replacements);
        if (expr.Over != null)
            copy.Over = RewriteSpec(expr.Over, replacements);
        return copy;
    }

    internal Expr? RewriteOptional(Expr? expr) => expr == null ? null : Rewrite(expr);

    private bool TryGetSlot(Expr expr, out int slot)
    {
        slot = -1;
        int source = Resolve(expr, out string name);
        return source >= 0 && _lifted[source] && _slots.TryGetValue(source + "." + name, out slot);
    }

    private int Resolve(Expr expr, out string name)
    {
        name = expr.Kind == ExprKind.Rowid ? "rowid" : expr.Name ?? "";
        int found = Unresolved;
        for (int i = 0; i < _from.Count; i++)
        {
            var item = _from[i];
            if (expr.TableName != null &&
                !string.Equals(expr.TableName, item.Alias ?? item.TableName ?? item.FuncName,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            if (!SourceHasColumn(i, name))
                continue;
            if (found >= 0)
                return Ambiguous;
            found = i;
        }

        return found;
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

        var item = _from[index];
        bool isRowidName = name.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase);
        return isRowidName && item.TableName != null && item.SubSelect == null &&
               _schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsView: false, WithoutRowid: false };
    }

    private WindowSpec RewriteSpec(WindowSpec spec, IReadOnlyDictionary<Expr, string>? replacements)
    {
        var copy = new WindowSpec
        {
            FrameType = spec.FrameType,
            FrameStart = spec.FrameStart,
            FrameEnd = spec.FrameEnd,
            FrameStartOffset = spec.FrameStartOffset == null ? null : Rewrite(spec.FrameStartOffset, replacements),
            FrameEndOffset = spec.FrameEndOffset == null ? null : Rewrite(spec.FrameEndOffset, replacements),
        };
        if (spec.PartitionBy != null)
        {
            copy.PartitionBy = new List<Expr>(spec.PartitionBy.Count);
            foreach (var part in spec.PartitionBy)
                copy.PartitionBy.Add(Rewrite(part, replacements));
        }

        if (spec.OrderBy != null)
        {
            copy.OrderBy = new List<OrderByItem>(spec.OrderBy.Count);
            foreach (var item in spec.OrderBy)
            {
                copy.OrderBy.Add(new OrderByItem
                {
                    Expr = Rewrite(item.Expr, replacements),
                    Desc = item.Desc,
                    NullsLast = item.NullsLast,
                });
            }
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
