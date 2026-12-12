using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class ResultAffinities
{
    private const int MaxDepth = 32;

    public static Affinity ColumnAffinity(
        Select select, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
        => Resolve(select, column, schema, visibleCtes, 0);

    private static Affinity Resolve(
        Select select, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes, int depth)
    {
        if (depth > MaxDepth)
            return Affinity.None;

        IReadOnlyList<CteDefinition>? ctes = DerivedTableColumns.WithCtes(visibleCtes, select.Ctes);
        if (select.Prior != null && Resolve(select.Prior, column, schema, ctes, depth) is var inherited && inherited != Affinity.None)
            return inherited;

        if (!DerivedTableColumns.TryLocateColumn(
                select, column, schema, ctes, out Expr? expression, out FromItem? starSource, out int sourceColumn))
            return Affinity.None;
        return starSource != null
            ? SourceColumnAffinity(starSource, sourceColumn, schema, ctes, depth)
            : ExpressionAffinity(expression!, select, schema, ctes, depth);
    }

    private static Affinity ExpressionAffinity(
        Expr expr, Select select, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
        => expr.Kind switch
        {
            ExprKind.Column => ReferenceAffinity(expr, select, schema, ctes, depth),
            ExprKind.Rowid => Affinity.Integer,
            ExprKind.Variable => expr.OuterAffinity,
            ExprKind.Cast => ExprCompiler.CastAffinity(expr.CastType),
            ExprKind.Subquery when expr.SubSelect != null => Resolve(expr.SubSelect, 0, schema, ctes, depth + 1),
            ExprKind.Function when ExprCompiler.IsAffinityTransparentFunction(expr) =>
                ExpressionAffinity(expr.Args![0], select, schema, ctes, depth),
            _ => Affinity.None,
        };

    private static Affinity ReferenceAffinity(
        Expr reference, Select select, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        string name = reference.Name ?? "";
        foreach (FromItem item in select.From)
        {
            if (reference.TableName != null &&
                !SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, reference.TableName))
                continue;
            List<string>? columns = DerivedTableColumns.SourceColumns(item, schema, ctes);
            int index = columns?.FindIndex(candidate => SqlIdentifier.Equals(candidate, name)) ?? -1;
            if (index >= 0)
                return SourceColumnAffinity(item, index, schema, ctes, depth);
        }

        return select.From.Count > 0 && SqlIdentifier.IsRowidName(name) ? Affinity.Integer : Affinity.None;
    }

    private static Affinity SourceColumnAffinity(
        FromItem item, int column, DatabaseSchema schema, IReadOnlyList<CteDefinition>? ctes, int depth)
    {
        if (item.SubSelect != null)
            return Resolve(item.SubSelect, column, schema, ctes, depth + 1);
        if (item.TableName == null)
            return Affinity.None;
        if (item.SchemaName == null && DerivedTableColumns.FindCte(ctes, item.TableName) is { } cte)
            return Resolve(cte.Body, column, schema, DerivedTableColumns.CtesBefore(ctes!, cte), depth + 1);
        if (schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { } table)
            return Affinity.None;
        if (table.IsView)
            return DerivedTableColumns.ViewSelect(table) is { } view
                ? Resolve(view, column, schema, null, depth + 1)
                : Affinity.None;
        return column < table.Columns.Count ? ExprCompiler.ColumnComparisonAffinity(table.Columns[column]) : Affinity.None;
    }
}
