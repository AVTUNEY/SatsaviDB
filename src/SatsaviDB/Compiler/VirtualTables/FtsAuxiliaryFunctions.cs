using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class FtsAuxiliaryFunctions
{
    internal const string Highlight = "FTS_HIGHLIGHT";
    internal const string Snippet = "FTS_SNIPPET";
    internal const string Bm25 = "FTS_BM25";
    internal const string Rank = "FTS_RANK";

    internal static bool IsBound(string? functionName) => functionName is Highlight or Snippet or Bm25 or Rank;

    internal static void Bind(Select select, DatabaseSchema schema)
    {
        foreach (FromItem item in select.From)
        {
            if (item.TableName == null || item.SubSelect != null ||
                schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { IsFts5: true } table)
                continue;
            var binder = new Binder(table, item.Alias, select);
            foreach (ResultColumn column in select.Columns)
            {
                if (column.Expression is { Kind: ExprKind.Column, TableName: null } reference && SqlIdentifier.Equals(reference.Name, "rank"))
                    column.Alias ??= reference.Name;
                binder.Visit(column.Expression);
            }
            binder.Visit(select.Where);
            select.GroupBy?.ForEach(binder.Visit);
            binder.Visit(select.Having);
            select.OrderBy?.ForEach(term => binder.Visit(term.Expr));
        }
    }

    private sealed class Binder
    {
        private readonly TableInfo _table;
        private readonly string? _alias;
        private readonly Expr _query;
        private readonly bool _rankIsAlias;

        internal Binder(TableInfo table, string? alias, Select select)
        {
            _table = table;
            _alias = alias;
            Expr? query = null;
            CollectQuery(select.Where, ref query);
            foreach (FromItem item in select.From)
                CollectQuery(item.JoinOn, ref query);
            _query = query ?? new Expr { Kind = ExprKind.Lit_Null };
            _rankIsAlias = table.ColumnIndex("rank") >= 0 || select.Columns.Exists(static column => SqlIdentifier.Equals(column.Alias, "rank"));
        }

        private void CollectQuery(Expr? condition, ref Expr? query)
        {
            if (condition is { Kind: ExprKind.Binary, Args: { Count: 2 } sides } && SqlIdentifier.Equals(condition.Name, "AND"))
            {
                CollectQuery(sides[0], ref query);
                CollectQuery(sides[1], ref query);
                return;
            }

            if (condition == null || !FtsMatchTarget.IsMatchTerm(condition, _alias, _table, out string? column))
                return;
            Expr term = AstCloner.Clone(FtsMatchTarget.Query(condition, column));
            query = query == null ? term : FtsMatchTarget.Both(query, term);
        }

        internal void Visit(Expr? expr)
        {
            if (expr == null)
                return;
            if (expr.Kind == ExprKind.Column && !_rankIsAlias && SqlIdentifier.Equals(expr.Name, "rank") &&
                (expr.TableName == null || SqlIdentifier.Equals(expr.TableName, _alias ?? _table.Name)))
            {
                expr.ReplaceWith(new Expr { Kind = ExprKind.Function, Name = Rank, Args = new List<Expr> { TableReference(), AstCloner.Clone(_query) } });
                return;
            }

            if (expr.Kind == ExprKind.Function && BoundName(expr.Name) is { } bound && expr.Args is { Count: > 0 } args &&
                FtsMatchTarget.Resolves(args[0], _alias, _table, out string? column) && column == null)
            {
                int expected = bound == Highlight ? 4 : bound == Snippet ? 6 : args.Count;
                if (args.Count != expected)
                    throw new SatsaviException($"wrong number of arguments to function {expr.Name!.ToLowerInvariant()}()");
                args.Insert(1, AstCloner.Clone(_query));
                expr.Name = bound;
            }

            expr.Args?.ForEach(Visit);
            Visit(expr.LeftExpr);
            Visit(expr.Filter);
            expr.Over?.PartitionBy?.ForEach(Visit);
            expr.Over?.OrderBy?.ForEach(term => Visit(term.Expr));
        }

        private Expr TableReference() => new() { Kind = ExprKind.Column, TableName = _alias ?? _table.Name, Name = _table.Name };

        private static string? BoundName(string? name) => name?.ToUpperInvariant() switch
        {
            "HIGHLIGHT" => Highlight,
            "SNIPPET" => Snippet,
            "BM25" => Bm25,
            _ => null,
        };
    }
}
