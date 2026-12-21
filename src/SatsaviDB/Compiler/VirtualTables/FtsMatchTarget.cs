using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class FtsMatchTarget
{
    internal static bool Resolves(Expr lhs, string? alias, TableInfo table, out string? column)
    {
        column = null;
        if (!table.IsFts5 || lhs.Kind != ExprKind.Column || lhs.Name == null)
            return false;

        if (lhs.TableName == null)
        {
            if (NamesTable(lhs.Name, alias, table))
                return true;
        }
        else
        {
            if (!NamesTable(lhs.TableName, alias, table))
                return false;
            if (SqlIdentifier.Equals(lhs.Name, table.Name))
                return true;
        }

        int index = table.ColumnIndex(lhs.Name);
        if (index <= 0)
            return false;
        column = table.Columns[index].Name;
        return true;
    }

    internal static bool IsMatchTerm(Expr expr, string? alias, TableInfo table, out string? column)
    {
        column = null;
        if (expr.Kind != ExprKind.Binary || expr.Args?.Count != 2)
            return false;
        if (SqlIdentifier.Equals(expr.Name, "MATCH"))
            return Resolves(expr.Args[0], alias, table, out column);
        return string.Equals(expr.Name, "=", StringComparison.Ordinal) &&
               Resolves(expr.Args[0], alias, table, out column) && column == null;
    }

    internal static Expr Query(Expr matchTerm, string? column)
    {
        Expr query = matchTerm.Args![1];
        if (column == null)
            return query;
        return Concat(Concat(Text("{" + column + "} : ("), query), Text(")"));
    }

    internal static Expr Both(Expr left, Expr right)
        => Concat(Concat(Concat(Concat(Text("("), left), Text(") AND (")), right), Text(")"));

    internal static void RewriteTableFunctionCalls(Select select, DatabaseSchema schema)
    {
        foreach (var item in select.From)
        {
            if (item.FuncName == null || item.FuncArgs is not { Count: 1 } args)
                continue;
            string? tableSchema = item.SchemaName ?? schema.SearchSchemaOf(item.FuncName);
            if (tableSchema == null || !schema.HasSchema(tableSchema) ||
                schema.FindTable(item.FuncName, tableSchema) is not { IsFts5: true } table)
                continue;

            item.SchemaName = tableSchema;
            item.TableName = item.FuncName;
            item.FuncName = null;
            item.FuncArgs = null;
            var match = new Expr
            {
                Kind = ExprKind.Binary,
                Name = "MATCH",
                Args = new List<Expr> { new() { Kind = ExprKind.Column, Name = item.Alias ?? table.Name }, args[0] },
            };
            if ((item.Join & JoinType.Left) != 0)
                item.JoinOn = And(item.JoinOn, match);
            else
                select.Where = And(select.Where, match);
        }
    }

    private static Expr And(Expr? left, Expr right)
        => left == null ? right : new() { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { left, right } };

    private static bool NamesTable(string name, string? alias, TableInfo table)
        => SqlIdentifier.Equals(name, table.Name) ||
           (alias != null && SqlIdentifier.Equals(name, alias));

    private static Expr Text(string value) => new() { Kind = ExprKind.Lit_String, StrVal = value };

    private static Expr Concat(Expr left, Expr right)
        => new() { Kind = ExprKind.Binary, Name = "||", Args = new List<Expr> { left, right } };
}
