using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class ResultCollations
{
    private const string Binary = "BINARY";
    private const int MaxDepth = 32;

    public static string? ColumnCollation(
        Select select, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        string? collation = Resolve(select, column, schema, visibleCtes, 0);
        return IndexInfo.IsBinaryCollation(collation) ? null : collation;
    }

    private static string? Resolve(
        Select select, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes, int depth)
    {
        if (depth > MaxDepth)
            return null;

        IReadOnlyList<CteDefinition>? ctes = DerivedTableColumns.WithCtes(visibleCtes, select.Ctes);
        if (select.Prior != null && Resolve(select.Prior, column, schema, ctes, depth) is { } inherited)
            return inherited;

        if (!DerivedTableColumns.TryLocateColumn(
                select, column, schema, ctes, out Expr? expression, out FromItem? starSource, out int sourceColumn))
            return null;
        return starSource != null
            ? ReferenceCollation(starSource, sourceColumn, schema, ctes, depth)
            : ExpressionCollation(expression, select, schema, ctes, depth);
    }

    private static string? ExpressionCollation(
        Expr? expr, Select select, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (expr != null)
            expr = ExprCompiler.CollatedOperand(expr);
        if (expr?.Collation != null)
            return expr.Collation;
        if (expr?.Kind == ExprKind.Variable)
            return expr.OuterCollation;
        if (expr is not { Kind: ExprKind.Column, Name: { } name })
            return null;

        foreach (FromItem item in select.From)
        {
            if (expr.TableName != null && !SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, expr.TableName))
                continue;
            List<string>? columns = DerivedTableColumns.SourceColumns(item, schema, ctes);
            int index = columns?.FindIndex(candidate => SqlIdentifier.Equals(candidate, name)) ?? -1;
            if (index >= 0)
                return ReferenceCollation(item, index, schema, ctes, depth);
        }

        return null;
    }

    private static string? ReferenceCollation(
        FromItem item, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
        => IsRowidAlias(item, column, schema, ctes) ? null : SourceColumnCollation(item, column, schema, ctes, depth) ?? Binary;

    private static bool IsRowidAlias(FromItem item, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes)
        => item is { SubSelect: null, TableName: { } name } &&
           (item.SchemaName != null || DerivedTableColumns.FindCte(ctes, name) == null) &&
           schema.FindTable(name, item.SchemaName ?? "main") is { IsView: false } table &&
           column < table.Columns.Count && table.Columns[column].IsRowidAlias;

    private static string? SourceColumnCollation(
        FromItem item, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (item.SubSelect != null)
            return Resolve(item.SubSelect, column, schema, ctes, depth + 1);
        if (item.TableName == null)
            return null;
        if (item.SchemaName == null && DerivedTableColumns.FindCte(ctes, item.TableName) is { } cte)
            return Resolve(cte.Body, column, schema, DerivedTableColumns.CtesBefore(ctes!, cte), depth + 1);
        if (schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { } table)
            return null;
        if (table.IsView)
            return DerivedTableColumns.ViewSelect(table) is { } view ? Resolve(view, column, schema, null, depth + 1) : null;
        return column < table.Columns.Count ? table.Columns[column].Collation : null;
    }
}
