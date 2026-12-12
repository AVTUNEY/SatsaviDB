using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SatsaviDB.Execution;
using SatsaviDB.Functions;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class ComparisonLiteralAffinity
{
    private static readonly ColumnInfo s_rowid = new() { Name = "rowid", TypeName = "INTEGER", PrimaryKey = true, IsRowidAlias = true };

    public static void Apply(Select select, DatabaseSchema schema)
    {
        for (var branch = select; branch != null; branch = branch.Prior)
        {
            var scope = BuildScope(branch, schema);
            if (scope == null)
                continue;
            Rewrite(branch.Where, scope);
            Rewrite(branch.Having, scope);
            foreach (var item in branch.From)
                Rewrite(item.JoinOn, scope);
        }
    }

    public static void Apply(Expr? where, string alias, TableInfo table)
        => Rewrite(where, new List<(string Alias, TableInfo? Table)> { (alias, table) });

    private static List<(string Alias, TableInfo? Table)>? BuildScope(Select select, DatabaseSchema schema)
    {
        if (select.From.Count == 0)
            return null;
        var scope = new List<(string Alias, TableInfo? Table)>(select.From.Count);
        foreach (var item in select.From)
        {
            string? name = item.Alias ?? item.TableName ?? item.FuncName;
            if (name == null)
                return null;
            TableInfo? table = null;
            if (item.TableName != null && item.SubSelect == null && item.ValuesList == null && item.FuncName == null &&
                !IsCteName(select, item.TableName))
            {
                var candidate = schema.FindTable(item.TableName, item.SchemaName ?? "main");
                if (candidate is { IsView: false })
                    table = candidate;
            }
            scope.Add((name, table));
        }
        return scope;
    }

    private static bool IsCteName(Select select, string name)
    {
        if (select.Ctes == null)
            return false;
        foreach (var cte in select.Ctes)
            if (SqlIdentifier.Equals(cte.Name, name))
                return true;
        return false;
    }

    private static void Rewrite(Expr? expr, List<(string Alias, TableInfo? Table)> scope)
    {
        if (expr == null)
            return;
        switch (expr.Kind)
        {
            case ExprKind.Binary when IsComparison(expr.Name) && expr.Args is { Count: 2 }:
                ConvertOperand(expr.Args[0], expr.Args[1], scope);
                ConvertOperand(expr.Args[1], expr.Args[0], scope);
                return;
            case ExprKind.Between when expr.Args is { Count: 3 }:
                ConvertOperand(expr.Args[0], expr.Args[1], scope);
                ConvertOperand(expr.Args[0], expr.Args[2], scope);
                return;
            case ExprKind.In_List when expr.Args is { Count: >= 2 }:
                for (int i = 1; i < expr.Args.Count; i++)
                    ConvertOperand(expr.Args[0], expr.Args[i], scope);
                return;
            case ExprKind.Subquery:
            case ExprKind.In_Select:
            case ExprKind.Exists:
                return;
        }

        if (expr.Args != null)
            foreach (var arg in expr.Args)
                Rewrite(arg, scope);
    }

    private static void ConvertOperand(Expr column, Expr value, List<(string Alias, TableInfo? Table)> scope)
    {
        ColumnInfo? info = column.Kind switch
        {
            ExprKind.Column => TryResolve(column, scope),
            ExprKind.Rowid => s_rowid,
            _ => null,
        };
        if (info == null)
            return;
        Affinity columnAffinity = ExprCompiler.ColumnComparisonAffinity(info);
        Affinity affinity = ExprCompiler.CombineComparisonAffinity(columnAffinity, value.OuterAffinity);
        if (value.Kind == ExprKind.Variable)
        {
            if (ExprCompiler.IsNumericAffinity(affinity) && !ExprCompiler.IsNumericAffinity(columnAffinity))
            {
                HideFromIndexes(column);
                return;
            }

            if (!QueryPlanningHelpers.IsIntegerPrimaryKey(info))
                value.ComparisonAffinity = affinity;
            return;
        }
        ConvertLiteral(value, affinity);
    }

    private static void HideFromIndexes(Expr column)
    {
        var plain = column.ShallowCopy();
        column.ReplaceWith(new Expr { Kind = ExprKind.Unary, Name = "+", Args = new List<Expr> { plain } });
    }

    internal static void ConvertLiteral(Expr literal, Affinity affinity)
    {
        if (affinity == Affinity.Text)
        {
            if (literal.Kind == ExprKind.Lit_Int)
                SetText(literal, literal.IntVal.ToString(CultureInfo.InvariantCulture));
            else if (literal.Kind == ExprKind.Lit_Float)
                SetText(literal, VdbeMem.FormatDouble(literal.FloatVal));
            return;
        }

        if (!ExprCompiler.IsNumericAffinity(affinity) || literal.Kind != ExprKind.Lit_String)
            return;
        byte[] text = Encoding.UTF8.GetBytes(literal.StrVal ?? string.Empty);
        switch (SqlNumericText.ClassifyText(text, out long integer, out double real))
        {
            case SqlNumericKind.Integer:
                literal.Kind = ExprKind.Lit_Int;
                literal.IntVal = integer;
                literal.StrVal = null;
                break;
            case SqlNumericKind.Real:
                literal.Kind = ExprKind.Lit_Float;
                literal.FloatVal = real;
                literal.StrVal = null;
                break;
        }
    }

    private static void SetText(Expr literal, string text)
    {
        literal.Kind = ExprKind.Lit_String;
        literal.StrVal = text;
    }

    private static ColumnInfo? TryResolve(Expr column, List<(string Alias, TableInfo? Table)> scope)
    {
        string name = column.Name ?? "";
        ColumnInfo? found = null;
        bool namesAlias = column.TableName != null && scope.Exists(source => SqlIdentifier.Equals(source.Alias, column.TableName));
        foreach (var (alias, table) in scope)
        {
            if (column.TableName != null && !SqlIdentifier.Equals(namesAlias ? alias : table?.Name, column.TableName))
                continue;
            if (table == null)
                return null;
            int index = table.ColumnIndex(name);
            if (index < 0 && !table.WithoutRowid && SqlIdentifier.IsRowidName(name))
                return s_rowid;
            if (index < 0)
                continue;
            if (found != null)
                return null;
            found = table.Columns[index];
        }
        return found;
    }

    private static bool IsComparison(string? op) => op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=" or "IS" or "IS NOT";
}
