using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class DerivedTableColumns
{
    private const int MaxDepth = 32;

    public static List<string>? OutputNames(Select select, DatabaseSchema? schema, IReadOnlyList<CteDefinition>? visibleCtes)
        => OutputNames(select, schema, visibleCtes, 0, resolveReferences: false);

    private static List<string>? OutputNames(
        Select select, DatabaseSchema? schema, IReadOnlyList<CteDefinition>? visibleCtes, int depth, bool resolveReferences)
    {
        if (depth > MaxDepth)
            return null;

        Select first = select;
        while (first.Prior != null)
            first = first.Prior;

        IReadOnlyList<CteDefinition>? ctes = WithCtes(visibleCtes, select.Ctes ?? first.Ctes);
        var names = new List<string>(first.Columns.Count);
        for (int i = 0; i < first.Columns.Count; i++)
        {
            ResultColumn column = first.Columns[i];
            string? starTable = StarQualifier(column, out bool isStar);
            if (isStar)
            {
                if (!TryExpandStar(first, starTable, schema, ctes, depth, names))
                    return null;
                continue;
            }

            string? resolved = resolveReferences && column.Alias == null && column.Expression != null
                ? ReferencedName(first, column.Expression, schema, ctes, depth)
                : null;
            names.Add(column.Alias ?? resolved ?? (column.Expression?.Kind == ExprKind.Column ? column.Expression.Name : null)
                ?? column.SourceName ?? $"col{names.Count}");
        }
        return UniqueNames(names);
    }

    public static List<string> UniqueNames(IReadOnlyList<string> names)
    {
        var unique = new List<string>(names.Count);
        var seen = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (string original in names)
        {
            string name = original;
            int count = 0;
            while (!seen.Add(name))
            {
                int length = name.Length;
                int j = length - 1;
                while (j > 0 && char.IsAsciiDigit(name[j]))
                    j--;
                if (j > 0 && j < length - 1 && name[j] == ':')
                    length = j;
                name = name[..length] + ":" + (++count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            unique.Add(name);
        }

        return unique;
    }

    public static List<string?>? OutputNameOverrides(Select select, DatabaseSchema schema)
    {
        Select first = select;
        while (first.Prior != null)
            first = first.Prior;

        IReadOnlyList<CteDefinition>? ctes = WithCtes(null, select.Ctes ?? first.Ctes);
        if (!MayRenameResultColumns(first, schema, ctes))
            return null;
        var overrides = new List<string?>(first.Columns.Count);
        var expanded = new List<string>();
        foreach (ResultColumn column in first.Columns)
        {
            string? starTable = StarQualifier(column, out bool isStar);
            if (isStar)
            {
                expanded.Clear();
                if (!TryExpandStar(first, starTable, schema, ctes, 0, expanded))
                    return null;
                overrides.AddRange(expanded);
                continue;
            }

            if (column.Alias != null)
                overrides.Add(null);
            else if (column.Expression is { } expression && IsReference(expression))
                overrides.Add(ReferencedName(first, expression, schema, ctes, 0) ?? column.SourceName);
            else
                overrides.Add(column.SourceName);
        }
        return overrides;
    }

    private static bool MayRenameResultColumns(Select first, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
    {
        foreach (ResultColumn column in first.Columns)
        {
            if (column.Alias != null)
                continue;
            if (column.SourceName != null)
                return true;
            if (column.Expression is { Kind: ExprKind.Column } reference && SqlIdentifier.IsRowidName(reference.Name))
                return true;
            StarQualifier(column, out bool isStar);
            if ((isStar || column.Expression is { Kind: ExprKind.Column }) && HasDerivedSource(first, schema, ctes))
                return true;
        }
        return false;
    }

    private static bool HasDerivedSource(Select first, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
    {
        if (first.From == null)
            return false;
        foreach (FromItem item in first.From)
        {
            if (item.TableName == null || FindCte(ctes, item.TableName) != null ||
                schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { IsView: false })
                return true;
        }
        return false;
    }

    private static TableInfo? PlainTable(FromItem item, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
    {
        if (item.TableName == null || item.SubSelect != null || item.ValuesList != null || item.FuncName != null ||
            (item.SchemaName == null && FindCte(ctes, item.TableName) != null))
            return null;
        return schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsView: false, Columns.Count: > 0 } table
            ? table
            : null;
    }

    private static bool IsReference(Expr expression)
        => expression.Kind is ExprKind.Rowid or ExprKind.Column && expression.Collation == null;

    private static string? ReferencedName(
        Select select, Expr reference, DatabaseSchema? schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (!IsReference(reference) || select.From == null || schema == null)
            return null;
        string name = reference.Kind == ExprKind.Rowid ? "rowid" : reference.Name ?? "";
        foreach (FromItem item in select.From)
        {
            if (reference.TableName != null &&
                !SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, reference.TableName))
                continue;
            if (PlainTable(item, schema, ctes) is { } table)
            {
                int index = table.ColumnIndex(name);
                if (index >= 0)
                    return table.Columns[index].Name;
                continue;
            }
            List<string>? columns = SourceColumns(item, schema, ctes, depth);
            if (columns == null)
                return null;
            foreach (string column in columns)
            {
                if (SqlIdentifier.Equals(column, name))
                    return column;
            }
        }
        if (reference.Kind == ExprKind.Rowid || SqlIdentifier.IsRowidName(name))
            return RowidAliasName(select, reference, schema) ?? RowidSourceName(select, reference, schema);
        return null;
    }

    private static string? RowidSourceName(Select select, Expr rowid, DatabaseSchema schema)
    {
        TableInfo? table = RowidSourceTable(select, rowid, schema);
        return table == null || table.IsView || table.WithoutRowid ? null : "rowid";
    }

    private static TableInfo? RowidSourceTable(Select select, Expr rowid, DatabaseSchema schema)
    {
        FromItem? source = null;
        foreach (FromItem item in select.From)
        {
            if (rowid.TableName == null || SqlIdentifier.Equals(item.Alias ?? item.TableName, rowid.TableName))
            {
                if (source != null)
                    return null;
                source = item;
            }
        }
        if (source?.TableName == null || source.SubSelect != null)
            return null;
        return schema.FindTable(source.TableName, source.SchemaName ?? "main");
    }

    private static string? RowidAliasName(Select select, Expr rowid, DatabaseSchema schema)
    {
        TableInfo? table = RowidSourceTable(select, rowid, schema);
        if (table == null || table.IsView || table.WithoutRowid)
            return null;
        if (rowid.Kind == ExprKind.Column && table.ColumnIndex(rowid.Name!) >= 0)
            return null;
        foreach (ColumnInfo column in table.Columns)
        {
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
                return column.Name;
        }
        return null;
    }

    private static string? StarQualifier(ResultColumn column, out bool isStar)
    {
        isStar = column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;
        return column.TableStar ?? (column.Expression?.Kind == ExprKind.Star ? column.Expression.TableName : null);
    }

    private static bool TryExpandStar(
        Select select,
        string? qualifier,
        DatabaseSchema? schema,
        IReadOnlyList<CteDefinition>? ctes,
        int depth,
        List<string> names)
    {
        if (select.From == null || select.From.Count == 0)
            return false;

        var sources = new List<List<string>>(select.From.Count);
        foreach (FromItem item in select.From)
        {
            List<string>? columns = SourceColumns(item, schema, ctes, depth);
            if (columns == null)
                return false;
            sources.Add(columns);
        }

        bool matched = false;
        for (int i = 0; i < select.From.Count; i++)
        {
            FromItem item = select.From[i];
            if (qualifier != null)
            {
                string? bindingName = item.Alias ?? item.TableName ?? item.FuncName;
                if (!SqlIdentifier.Equals(bindingName, qualifier))
                    continue;
                names.AddRange(sources[i]);
                matched = true;
                continue;
            }

            List<string>? shared = i == 0 ? null : SharedJoinColumns(item, sources, i);
            foreach (string name in sources[i])
            {
                if (shared == null || !Contains(shared, name))
                    names.Add(name);
            }
            matched = true;
        }
        return matched;
    }

    internal static bool TryLocateColumn(
        Select select,
        int column,
        DatabaseSchema schema,
        IReadOnlyList<CteDefinition>? ctes,
        out Expr? expression,
        out FromItem? starSource,
        out int sourceColumn)
    {
        expression = null;
        starSource = null;
        sourceColumn = -1;
        int remaining = column;
        foreach (ResultColumn result in select.Columns)
        {
            string? qualifier = StarQualifier(result, out bool isStar);
            if (!isStar)
            {
                if (remaining-- > 0)
                    continue;
                expression = result.Expression;
                return expression != null;
            }

            foreach (FromItem item in select.From)
            {
                if (qualifier != null && !SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, qualifier))
                    continue;
                if (SourceColumns(item, schema, ctes) is not { } names)
                    return false;
                List<string>? shared = qualifier == null ? SharedJoinColumns(select, item, schema, ctes) : null;
                for (int i = 0; i < names.Count; i++)
                {
                    if ((shared != null && Contains(shared, names[i])) || remaining-- > 0)
                        continue;
                    starSource = item;
                    sourceColumn = i;
                    return true;
                }
            }
        }

        return false;
    }

    internal static List<string>? SharedJoinColumns(
        Select select, FromItem item, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
    {
        if (item.JoinUsing != null || (item.Join & JoinType.Natural) == 0)
            return item.JoinUsing;

        int rightIndex = select.From.IndexOf(item);
        var sources = new List<List<string>>(rightIndex + 1);
        for (int i = 0; i <= rightIndex; i++)
        {
            if (SourceColumns(select.From[i], schema, ctes) is not { } columns)
                return null;
            sources.Add(columns);
        }
        return rightIndex == 0 ? null : SharedJoinColumns(item, sources, rightIndex);
    }

    private static List<string>? SharedJoinColumns(FromItem item, List<List<string>> sources, int rightIndex)
    {
        if (item.JoinUsing != null)
            return item.JoinUsing;
        if ((item.Join & JoinType.Natural) == 0)
            return null;

        var shared = new List<string>();
        foreach (string name in sources[rightIndex])
        {
            for (int left = 0; left < rightIndex; left++)
            {
                if (Contains(sources[left], name))
                {
                    shared.Add(name);
                    break;
                }
            }
        }
        return shared;
    }

    public static List<string>? SourceColumns(FromItem item, DatabaseSchema? schema, IReadOnlyList<CteDefinition>? ctes)
        => SourceColumns(item, schema, ctes, 0);

    private static List<string>? SourceColumns(FromItem item, DatabaseSchema? schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (item.SubSelect != null)
            return OutputNames(item.SubSelect, schema, ctes, depth + 1, resolveReferences: false);

        if (item.ValuesList != null)
        {
            int count = item.ValuesList.Count > 0 ? item.ValuesList[0].Count : 1;
            var columns = new List<string>(count);
            for (int i = 0; i < count; i++)
                columns.Add(item.ValuesColumns != null && i < item.ValuesColumns.Count ? item.ValuesColumns[i] : $"column{i + 1}");
            return columns;
        }

        if (item.FuncName != null)
            return ColumnNames(MetadataCompiler.MakeTvfTableInfo(item.FuncName, item.Alias ?? item.FuncName));

        if (item.TableName == null)
            return null;

        if (item.SchemaName == null && FindCte(ctes, item.TableName) is { } cte)
            return cte.ColumnNames is { Count: > 0 }
                ? UniqueNames(cte.ColumnNames)
                : OutputNames(cte.Body, schema, CtesBefore(ctes!, cte), depth + 1, resolveReferences: false);

        TableInfo? table = schema?.FindTable(item.TableName, item.SchemaName ?? "main");
        if (table == null)
            return null;
        if (table.IsView)
            return ViewSelect(table) is { } view ? OutputNames(view, schema, null, depth + 1, resolveReferences: true) : null;
        if (table.Columns.Count == 0)
            return null;
        return ColumnNames(table);
    }

    internal static Select? ViewSelect(TableInfo view)
    {
        if (view.Sql != null && new Parser(view.Sql).ParseOne() is CreateTableStmt { IsView: true, AsSelect: { } select })
            return select;
        return string.IsNullOrEmpty(view.ViewSql) ? null : new Parser(view.ViewSql).ParseSelect();
    }

    private static List<string> ColumnNames(TableInfo table)
    {
        var columns = new List<string>(table.Columns.Count);
        foreach (ColumnInfo column in table.Columns)
            columns.Add(column.Name);
        return columns;
    }

    internal static IReadOnlyList<CteDefinition>? WithCtes(IReadOnlyList<CteDefinition>? outer, List<CteDefinition>? own)
    {
        if (own == null || own.Count == 0)
            return outer;
        if (outer == null || outer.Count == 0)
            return own;
        var combined = new List<CteDefinition>(outer.Count + own.Count);
        combined.AddRange(outer);
        combined.AddRange(own);
        return combined;
    }

    internal static CteDefinition? FindCte(IReadOnlyList<CteDefinition>? ctes, string name)
    {
        if (ctes == null)
            return null;
        for (int i = ctes.Count - 1; i >= 0; i--)
        {
            if (SqlIdentifier.Equals(ctes[i].Name, name))
                return ctes[i];
        }
        return null;
    }

    internal static IReadOnlyList<CteDefinition> CtesBefore(IReadOnlyList<CteDefinition> ctes, CteDefinition cte)
    {
        var before = new List<CteDefinition>();
        foreach (CteDefinition candidate in ctes)
        {
            if (ReferenceEquals(candidate, cte))
                break;
            before.Add(candidate);
        }
        return before;
    }

    private static bool Contains(List<string> names, string name)
    {
        foreach (string candidate in names)
        {
            if (SqlIdentifier.Equals(candidate, name))
                return true;
        }
        return false;
    }
}
