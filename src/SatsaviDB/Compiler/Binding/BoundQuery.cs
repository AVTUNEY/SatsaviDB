using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum BoundExpressionKind
{
    Literal,
    Column,
    Unary,
    Binary,
    Function,
    Star,
    Unsupported,
}

internal sealed class BoundSelect
{
    public bool Distinct { get; set; }
    public List<BoundTable> From { get; } = new();
    public List<BoundProjection> Projections { get; } = new();
    public List<BoundExpression> GroupBy { get; } = new();
    public List<BoundExpression> Aggregates { get; } = new();
    public List<BoundOrderBy> OrderBy { get; } = new();
    public BoundExpression? Where { get; set; }
    public BoundExpression? Having { get; set; }
    public BoundExpression? Limit { get; set; }
    public BoundExpression? Offset { get; set; }
}

internal sealed class BoundTable
{
    public required TableInfo Table { get; init; }
    public required string TableName { get; init; }
    public required string SchemaName { get; init; }
    public string? Alias { get; init; }
    public int SourceIndex { get; init; }
    public JoinType JoinType { get; init; }
    public BoundExpression? JoinPredicate { get; set; }

    public string BindingName => Alias ?? TableName;
}

internal sealed class BoundProjection
{
    public required BoundExpression Expression { get; init; }
    public string? Alias { get; init; }
    public string OutputName { get; init; } = "";
}

internal sealed class BoundOrderBy
{
    public required BoundExpression Expression { get; init; }
    public bool Descending { get; init; }
    public bool NullsLast { get; init; }
}

internal sealed class BoundColumn
{
    public required BoundTable Table { get; init; }
    public required ColumnInfo Column { get; init; }
    public required string ColumnName { get; init; }
    public int ColumnIndex { get; init; }
    public string? TypeName { get; init; }
    public bool Nullable { get; init; }

    public bool IsHiddenRowid => ColumnIndex == -1 &&
                                 string.Equals(ColumnName, "rowid", StringComparison.OrdinalIgnoreCase);
}

internal sealed class BoundExpression
{
    public BoundExpressionKind Kind { get; init; }
    public ExprKind SourceKind { get; init; }
    public string? Name { get; init; }
    public object? LiteralValue { get; init; }
    public BoundColumn? Column { get; init; }
    public List<BoundExpression> Args { get; } = new();
    public Expr Source { get; init; } = new();
}

internal sealed class BindingScope
{
    private readonly List<BoundTable> _tables = new();
    private readonly Dictionary<string, BoundTable> _tablesByBindingName =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BoundTable> Tables => _tables;

    public void AddTable(BoundTable table)
    {
        if (!_tablesByBindingName.TryAdd(table.BindingName, table))
            throw new SatsaviException($"binder failure: duplicate table alias or name '{table.BindingName}'");

        if (table.Alias != null &&
            !_tablesByBindingName.ContainsKey(table.TableName))
        {
            _tablesByBindingName[table.TableName] = table;
        }

        _tables.Add(table);
    }

    public BoundTable ResolveTable(string name)
    {
        if (_tablesByBindingName.TryGetValue(name, out var table))
            return table;

        throw new SatsaviException($"binder failure: unknown table or alias '{name}'");
    }

    public BoundColumn ResolveColumn(string? tableName, string columnName)
    {
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            var table = ResolveTable(tableName);
            return ResolveColumnInTable(table, columnName);
        }

        BoundColumn? match = null;
        foreach (var table in _tables)
        {
            var columnIndex = table.Table.ColumnIndex(columnName);
            if (columnIndex < 0)
                continue;

            if (match != null)
                throw new SatsaviException($"binder failure: ambiguous column '{columnName}'");

            match = MakeColumn(table, columnIndex);
        }

        if (match == null && IsRowidAlias(columnName))
        {
            foreach (var table in _tables)
            {
                if (!TryResolveRowidAlias(table, out var rowidColumn))
                    continue;

                if (match != null)
                    throw new SatsaviException($"binder failure: ambiguous column '{columnName}'");

                match = rowidColumn;
            }
        }

        return match ?? throw new SatsaviException($"binder failure: unknown column '{columnName}'");
    }

    private static BoundColumn ResolveColumnInTable(BoundTable table, string columnName)
    {
        var columnIndex = table.Table.ColumnIndex(columnName);
        if (columnIndex < 0)
        {
            if (IsRowidAlias(columnName) &&
                TryResolveRowidAlias(table, out var rowidColumn))
            {
                return rowidColumn;
            }

            throw new SatsaviException($"binder failure: unknown column '{table.BindingName}.{columnName}'");
        }

        return MakeColumn(table, columnIndex);
    }

    private static bool TryResolveRowidAlias(BoundTable table, out BoundColumn column)
    {
        column = null!;
        if (table.Table.WithoutRowid)
            return false;

        var columnIndex = table.Table.PkColumnIndex;
        if (columnIndex < 0)
        {
            for (int i = 0; i < table.Table.Columns.Count; i++)
            {
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(table.Table.Columns[i]))
                {
                    columnIndex = i;
                    break;
                }
            }
        }

        if (columnIndex < 0 ||
            columnIndex >= table.Table.Columns.Count ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(table.Table.Columns[columnIndex]))
        {
            column = new BoundColumn
            {
                Table = table,
                Column = HiddenRowidColumn,
                ColumnName = "rowid",
                ColumnIndex = -1,
                TypeName = "INTEGER",
                Nullable = false,
            };
            return true;
        }

        column = MakeColumn(table, columnIndex);
        return true;
    }

    private static bool IsRowidAlias(string columnName)
        => string.Equals(columnName, "rowid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(columnName, "_rowid_", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(columnName, "oid", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHiddenRowidColumn(ColumnInfo column)
        => ReferenceEquals(column, HiddenRowidColumn) ||
           (column.Index == -1 &&
            string.Equals(column.Name, "rowid", StringComparison.OrdinalIgnoreCase));

    internal static ColumnInfo CreateHiddenRowidColumn() => HiddenRowidColumn;

    private static readonly ColumnInfo HiddenRowidColumn = new()
    {
        Name = "rowid",
        TypeName = "INTEGER",
        Index = -1,
        NotNull = true,
    };

    private static BoundColumn MakeColumn(BoundTable table, int columnIndex)
    {
        var column = table.Table.Columns[columnIndex];
        return new BoundColumn
        {
            Table = table,
            Column = column,
            ColumnName = column.Name,
            ColumnIndex = columnIndex,
            TypeName = column.TypeName,
            Nullable = !column.NotNull && !column.PrimaryKey,
        };
    }
}

internal static class BoundQueryValidator
{
    public static void Validate(BoundSelect select)
    {
        if (select == null)
            throw new SatsaviException("binder invariant validation failure: bound select is null");
        if (select.From.Count == 0)
            throw new SatsaviException("binder invariant validation failure: select has no bound sources");
        if (select.Projections.Count == 0)
            throw new SatsaviException("binder invariant validation failure: select has no bound projections");

        foreach (var projection in select.Projections)
            ValidateExpression(projection.Expression);

        foreach (var groupBy in select.GroupBy)
            ValidateExpression(groupBy);
        foreach (var aggregate in select.Aggregates)
            ValidateExpression(aggregate);
        foreach (var orderBy in select.OrderBy)
            ValidateExpression(orderBy.Expression);

        if (select.Where != null)
            ValidateExpression(select.Where);
        if (select.Having != null)
            ValidateExpression(select.Having);
        if (select.Limit != null)
            ValidateExpression(select.Limit);
        if (select.Offset != null)
            ValidateExpression(select.Offset);
    }

    private static void ValidateExpression(BoundExpression expression)
    {
        if (expression.Kind == BoundExpressionKind.Column)
        {
            var column = expression.Column;
            if (column == null)
                throw new SatsaviException("binder invariant validation failure: column expression has no column binding");
            if (!column.IsHiddenRowid &&
                (column.ColumnIndex < 0 || column.ColumnIndex >= column.Table.Table.Columns.Count))
            {
                throw new SatsaviException("binder invariant validation failure: column index out of range");
            }
        }

        foreach (var arg in expression.Args)
            ValidateExpression(arg);
    }
}
