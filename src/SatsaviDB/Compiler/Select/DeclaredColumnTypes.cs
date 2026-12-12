using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class DeclaredColumnTypes
{
    private const int MaxDepth = 32;

    internal static string? Of(Select select, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes, int depth = 0)
    {
        while (select.Prior != null)
            select = select.Prior;
        IReadOnlyList<CteDefinition>? ctes = DerivedTableColumns.WithCtes(visibleCtes, select.Ctes);
        if (depth > MaxDepth || !DerivedTableColumns.TryLocateColumn(
                select, column, schema, ctes, out Expr? expression, out FromItem? starSource, out int sourceColumn))
            return null;
        if (starSource != null)
            return OfSource(starSource, sourceColumn, schema, ctes, depth);
        if (expression is not { Kind: ExprKind.Column, Name: { } name })
            return null;

        foreach (FromItem item in select.From)
        {
            if (expression.TableName != null &&
                !SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, expression.TableName))
                continue;
            int position = DerivedTableColumns.SourceColumns(item, schema, ctes)?
                .FindIndex(candidate => SqlIdentifier.Equals(candidate, name)) ?? -1;
            if (position >= 0)
                return OfSource(item, position, schema, ctes, depth);
        }

        return null;
    }

    private static string? OfSource(
        FromItem item, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (item.SubSelect != null)
            return Of(item.SubSelect, column, schema, ctes, depth + 1);
        if (item.TableName == null)
            return null;
        if (item.SchemaName == null && DerivedTableColumns.FindCte(ctes, item.TableName) is { } cte)
            return Of(cte.Body, column, schema, DerivedTableColumns.CtesBefore(ctes!, cte), depth + 1);
        if (schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { } table)
            return null;
        if (table.IsView)
            return DerivedTableColumns.ViewSelect(table) is { } view ? Of(view, column, schema, null, depth + 1) : null;
        return column < table.Columns.Count ? table.Columns[column].TypeName : null;
    }
}
