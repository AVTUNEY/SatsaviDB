using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class CorrelatedReferences
{
    private sealed record Source(string? Name, List<string> Columns, bool HasRowid);

    private sealed class Scope
    {
        public List<Source> Sources { get; } = new();
        public HashSet<string> Aliases { get; } = new(SqlIdentifier.Comparer);
    }

    private readonly DatabaseSchema _schema;
    private readonly List<Expr> _references = new();
    private readonly List<Scope> _scopes = new();
    private bool _unknownSource;

    private CorrelatedReferences(DatabaseSchema schema) => _schema = schema;

    internal static List<Expr>? Find(Select subquery, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        var finder = new CorrelatedReferences(schema);
        finder.VisitSelect(subquery, visibleCtes);
        return finder._unknownSource ? null : finder._references;
    }

    private void VisitSelect(Select select, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        IReadOnlyList<CteDefinition>? ctes = DerivedTableColumns.WithCtes(visibleCtes, select.Ctes);
        foreach (CteDefinition cte in select.Ctes ?? [])
            VisitSelect(cte.Body, DerivedTableColumns.CtesBefore(ctes!, cte));
        for (Select? branch = select; branch != null; branch = branch.Prior)
            VisitBranch(branch, branch == select ? ctes : DerivedTableColumns.WithCtes(ctes, branch.Ctes));
    }

    private void VisitBranch(Select branch, IReadOnlyList<CteDefinition>? ctes)
    {
        var scope = new Scope();
        foreach (FromItem item in branch.From)
        {
            if (item.SubSelect != null)
                VisitSelect(item.SubSelect, ctes);
            if (DerivedTableColumns.SourceColumns(item, _schema, ctes) is not { } columns)
            {
                _unknownSource = true;
                return;
            }
            bool isTable = item.TableName != null && DerivedTableColumns.FindCte(ctes, item.TableName) == null;
            scope.Sources.Add(new Source(item.Alias ?? item.TableName ?? item.FuncName, columns, isTable));
        }

        foreach (ResultColumn column in branch.Columns)
        {
            if (column.Alias != null)
                scope.Aliases.Add(column.Alias);
        }

        _scopes.Add(scope);
        foreach (FromItem item in branch.From)
        {
            Visit(item.JoinOn, ctes);
            VisitAll(item.FuncArgs, ctes);
            foreach (List<Expr> row in item.ValuesList ?? [])
                VisitAll(row, ctes);
        }
        foreach (ResultColumn column in branch.Columns)
            Visit(column.Expression, ctes);
        Visit(branch.Where, ctes);
        VisitAll(branch.GroupBy, ctes);
        Visit(branch.Having, ctes);
        VisitOrder(branch.OrderBy, ctes);
        Visit(branch.Limit, ctes);
        Visit(branch.Offset, ctes);
        foreach ((string _, WindowSpec spec) in branch.WindowDefs ?? [])
            VisitWindow(spec, ctes);
        _scopes.RemoveAt(_scopes.Count - 1);
    }

    private void Visit(Expr? expr, IReadOnlyList<CteDefinition>? ctes)
    {
        if (expr == null)
            return;
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
        {
            if (!ResolvesInside(expr.TableName, expr.Kind == ExprKind.Rowid ? "rowid" : expr.Name ?? ""))
                _references.Add(expr);
            return;
        }

        VisitAll(expr.Args, ctes);
        Visit(expr.LeftExpr, ctes);
        Visit(expr.Filter, ctes);
        if (expr.Over != null)
            VisitWindow(expr.Over, ctes);
        if (expr.SubSelect != null)
            VisitSelect(expr.SubSelect, ctes);
    }

    private void VisitAll(List<Expr>? expressions, IReadOnlyList<CteDefinition>? ctes)
    {
        foreach (Expr expression in expressions ?? [])
            Visit(expression, ctes);
    }

    private void VisitOrder(List<OrderByItem>? items, IReadOnlyList<CteDefinition>? ctes)
    {
        foreach (OrderByItem item in items ?? [])
            Visit(item.Expr, ctes);
    }

    private void VisitWindow(WindowSpec spec, IReadOnlyList<CteDefinition>? ctes)
    {
        VisitAll(spec.PartitionBy, ctes);
        VisitOrder(spec.OrderBy, ctes);
        Visit(spec.FrameStartOffset, ctes);
        Visit(spec.FrameEndOffset, ctes);
    }

    private bool ResolvesInside(string? qualifier, string name)
    {
        foreach (Scope scope in _scopes)
        {
            if (qualifier == null && scope.Aliases.Contains(name))
                return true;
            foreach (Source source in scope.Sources)
            {
                if (qualifier != null && !SqlIdentifier.Equals(source.Name, qualifier))
                    continue;
                if ((source.HasRowid && SqlIdentifier.IsRowidName(name)) ||
                    source.Columns.Exists(column => SqlIdentifier.Equals(column, name)))
                    return true;
            }
        }
        return false;
    }
}
