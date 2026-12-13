using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class CorrelatedSubqueryBinder
{
    private sealed class SourceScope
    {
        public readonly List<(string Name, TableInfo? Table)> Sources = new();
        public readonly HashSet<string> ResultAliases = new(SqlIdentifier.Comparer);
        public List<FromItem>? DerivedSources;
        public List<List<string>>? DerivedColumns;
        public bool HasOpenSource;
    }

    private readonly struct SavedExpr
    {
        public SavedExpr(Expr node)
        {
            Node = node;
            Kind = node.Kind;
            Name = node.Name;
            TableName = node.TableName;
            VarNumber = node.VarNumber;
            VarName = node.VarName;
            Collation = node.Collation;
            OuterAffinity = node.OuterAffinity;
            OuterCollation = node.OuterCollation;
        }

        public Expr Node { get; }
        public ExprKind Kind { get; }
        public string? Name { get; }
        public string? TableName { get; }
        public int VarNumber { get; }
        public string? VarName { get; }
        public string? Collation { get; }
        public Execution.Affinity OuterAffinity { get; }
        public string? OuterCollation { get; }

        public void Restore()
        {
            Node.Kind = Kind;
            Node.Name = Name;
            Node.TableName = TableName;
            Node.VarNumber = VarNumber;
            Node.VarName = VarName;
            Node.Collation = Collation;
            Node.OuterAffinity = OuterAffinity;
            Node.OuterCollation = OuterCollation;
        }
    }

    private sealed class RewriteState
    {
        public RewriteState(CompileContext outer) => Outer = outer;

        public CompileContext Outer { get; }
        public List<SavedExpr> Saved { get; } = new();
        public List<Expr> Arguments { get; } = new();
        public Dictionary<string, int> ArgumentByKey { get; } = new(ExpressionText.Comparer);
        public HashSet<string> CteNames { get; } = new(SqlIdentifier.Comparer);
        public List<CteDefinition> Ctes { get; } = new();
        public bool IncludeTopPrior { get; init; } = true;
    }

    public static string Serialize(Select subquery, CompileContext outer, out List<Expr> arguments)
        => Serialize(subquery, outer, StatementSerializer.SelectToSql, includePrior: true, out arguments);

    public static string Serialize(
        Select subquery,
        CompileContext outer,
        Func<Select, string> serializer,
        bool includePrior,
        out List<Expr> arguments)
    {
        var state = new RewriteState(outer) { IncludeTopPrior = includePrior };
        try
        {
            RewriteSelect(subquery, new List<SourceScope>(), state);
            arguments = state.Arguments;
            return serializer(subquery);
        }
        finally
        {
            for (int i = state.Saved.Count - 1; i >= 0; i--)
                state.Saved[i].Restore();
        }
    }

    private static void RewriteSelect(Select select, List<SourceScope> scopes, RewriteState state)
    {
        var scope = new SourceScope();
        if (select.Ctes != null)
        {
            foreach (var cte in select.Ctes)
            {
                state.CteNames.Add(cte.Name);
                state.Ctes.Add(cte);
                RewriteSelect(cte.Body, scopes, state);
            }
        }

        foreach (var from in select.From)
        {
            if (from.SubSelect != null)
                RewriteSelect(from.SubSelect, scopes, state);
            string? name = from.Alias ?? from.TableName ?? from.FuncName;
            TableInfo? table = from.TableName != null && from.SubSelect == null && from.ValuesList == null && from.FuncName == null
                ? state.Outer.Schema.FindTable(from.TableName, from.SchemaName ?? "main")
                : null;
            if (table != null && (table.IsView || state.CteNames.Contains(from.TableName!) || state.Outer.CteDefs.ContainsKey(from.TableName!)))
                table = null;
            if (table == null)
                (scope.DerivedSources ??= new List<FromItem>()).Add(from);
            if (name != null)
                scope.Sources.Add((name, table));
        }

        foreach (var column in select.Columns)
            if (column.Alias != null)
                scope.ResultAliases.Add(column.Alias);

        scopes.Add(scope);
        try
        {
            foreach (var from in select.From)
            {
                RewriteExpr(from.JoinOn, scopes, state);
                if (from.FuncArgs != null)
                    foreach (var arg in from.FuncArgs)
                        RewriteExpr(arg, scopes, state);
                if (from.ValuesList != null)
                    foreach (var row in from.ValuesList)
                        foreach (var value in row)
                            RewriteExpr(value, scopes, state);
            }

            foreach (var column in select.Columns)
                RewriteExpr(column.Expression, scopes, state);
            RewriteExpr(select.Where, scopes, state);
            if (select.GroupBy != null)
                foreach (var expr in select.GroupBy)
                    RewriteExpr(expr, scopes, state);
            RewriteExpr(select.Having, scopes, state);
            if (select.OrderBy != null)
                foreach (var item in select.OrderBy)
                    RewriteExpr(item.Expr, scopes, state);
            RewriteExpr(select.Limit, scopes, state);
            RewriteExpr(select.Offset, scopes, state);
            if (select.WindowDefs != null)
                foreach (var (_, spec) in select.WindowDefs)
                    RewriteWindow(spec, scopes, state);
        }
        finally
        {
            scopes.RemoveAt(scopes.Count - 1);
        }

        if (select.Prior != null && (scopes.Count > 0 || state.IncludeTopPrior))
            RewriteSelect(select.Prior, scopes, state);
    }

    private static void RewriteWindow(WindowSpec? spec, List<SourceScope> scopes, RewriteState state)
    {
        if (spec == null)
            return;
        if (spec.PartitionBy != null)
            foreach (var expr in spec.PartitionBy)
                RewriteExpr(expr, scopes, state);
        if (spec.OrderBy != null)
            foreach (var item in spec.OrderBy)
                RewriteExpr(item.Expr, scopes, state);
        RewriteExpr(spec.FrameStartOffset, scopes, state);
        RewriteExpr(spec.FrameEndOffset, scopes, state);
    }

    private static void RewriteExpr(Expr? expr, List<SourceScope> scopes, RewriteState state)
    {
        if (expr == null)
            return;

        switch (expr.Kind)
        {
            case ExprKind.Column:
                if (expr.Name != null && !ResolvesInside(expr.TableName, expr.Name, scopes, state) &&
                    ResolvesOutside(expr.TableName, expr.Name, state.Outer))
                {
                    BindArgument(expr, new Expr { Kind = ExprKind.Column, TableName = expr.TableName, Name = expr.Name }, state);
                }
                return;
            case ExprKind.Rowid:
                if (expr.TableName != null && !ResolvesInside(expr.TableName, null, scopes, state) &&
                    ResolvesOutside(expr.TableName, null, state.Outer))
                {
                    BindArgument(expr, new Expr { Kind = ExprKind.Rowid, TableName = expr.TableName }, state);
                }
                return;
            case ExprKind.Variable:
                BindArgument(expr, expr.ShallowCopy(), state);
                return;
        }

        Expr? collationSource = ImplicitCollationSource(expr);
        string? implicitCollation = collationSource == null
            ? null
            : ExprCompiler.GetOrderByCollation(collationSource, state.Outer);
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                RewriteExpr(arg, scopes, state);
        if (implicitCollation != null && collationSource!.Kind == ExprKind.Variable)
            collationSource.Collation = implicitCollation;
        RewriteExpr(expr.LeftExpr, scopes, state);
        RewriteExpr(expr.Filter, scopes, state);
        RewriteWindow(expr.Over, scopes, state);
        if (expr.SubSelect != null)
            RewriteSelect(expr.SubSelect, scopes, state);
    }

    private static Expr? ImplicitCollationSource(Expr expr)
    {
        bool compares = expr.Kind is ExprKind.In_List or ExprKind.In_Select or ExprKind.Between ||
            (expr.Kind == ExprKind.Binary && expr.Name is "=" or "!=" or "<" or "<=" or ">" or ">=" or "IS" or "IS NOT");
        if (!compares || expr.Args!.Exists(static arg => arg.Collation != null))
            return null;
        if (expr.Args[0].Kind == ExprKind.Column)
            return expr.Args[0];
        return expr.Kind == ExprKind.Binary && expr.Args[1].Kind == ExprKind.Column ? expr.Args[1] : null;
    }

    private static void LoadDerivedColumns(SourceScope scope, RewriteState state)
    {
        if (scope.DerivedSources == null || scope.DerivedColumns != null)
            return;

        scope.DerivedColumns = new List<List<string>>(scope.DerivedSources.Count);
        foreach (FromItem source in scope.DerivedSources)
        {
            List<string>? columns = source.FuncName == null
                ? DerivedTableColumns.SourceColumns(source, state.Outer.Schema, state.Ctes)
                : null;
            if (columns == null)
                scope.HasOpenSource = true;
            else
                scope.DerivedColumns.Add(columns);
        }
    }

    private static bool IsDerivedColumn(SourceScope scope, string columnName)
        => scope.DerivedColumns != null &&
           scope.DerivedColumns.Exists(columns => columns.Exists(name => SqlIdentifier.Equals(name, columnName)));

    private static bool ResolvesInside(string? tableName, string? columnName, List<SourceScope> scopes, RewriteState state)
    {
        for (int i = scopes.Count - 1; i >= 0; i--)
        {
            var scope = scopes[i];
            if (tableName != null)
            {
                foreach (var (name, table) in scope.Sources)
                {
                    if (SqlIdentifier.Equals(name, tableName) &&
                        (columnName == null || IsRowidName(columnName) || ExposesColumn(scope, name, table, columnName, state)))
                        return true;
                }
                continue;
            }

            LoadDerivedColumns(scope, state);
            if (scope.HasOpenSource || IsRowidName(columnName!) && scope.Sources.Count > 0 ||
                IsDerivedColumn(scope, columnName!))
                return true;
            foreach (var (_, table) in scope.Sources)
                if (table != null && table.ColumnIndex(columnName!) >= 0)
                    return true;
            if (scope.ResultAliases.Contains(columnName!))
                return true;
        }
        return false;
    }

    private static bool ExposesColumn(SourceScope scope, string name, TableInfo? table, string columnName, RewriteState state)
    {
        if (table != null)
            return table.ColumnIndex(columnName) >= 0;
        FromItem? source = scope.DerivedSources?.Find(
            item => SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, name));
        if (source == null || source.FuncName != null ||
            DerivedTableColumns.SourceColumns(source, state.Outer.Schema, state.Ctes) is not { } columns)
            return true;
        return columns.Exists(column => SqlIdentifier.Equals(column, columnName));
    }

    private static bool ResolvesOutside(string? tableName, string? columnName, CompileContext outer)
    {
        foreach (var (alias, table, _) in outer.Tables)
        {
            if (tableName != null &&
                !SqlIdentifier.Equals(alias, tableName) &&
                !SqlIdentifier.Equals(table.Name, tableName))
            {
                continue;
            }

            if (columnName == null || IsRowidName(columnName) || table.ColumnIndex(columnName) >= 0)
                return true;
        }

        return tableName != null && outer.RowTable != null && SqlIdentifier.Equals(outer.RowTableName, tableName) &&
               (columnName == null || IsRowidName(columnName) || outer.RowTable.ColumnIndex(columnName) >= 0);
    }

    private static bool IsRowidName(string name)
        => SqlIdentifier.Equals(name, "rowid") ||
           SqlIdentifier.Equals(name, "oid") ||
           SqlIdentifier.Equals(name, "_rowid_");

    private static void BindArgument(Expr node, Expr outerValue, RewriteState state)
    {
        string key = outerValue.Kind switch
        {
            ExprKind.Variable => "v:" + (outerValue.VarName ?? "?" + outerValue.VarNumber),
            ExprKind.Rowid => "r:" + outerValue.TableName,
            _ => "c:" + outerValue.TableName + "." + outerValue.Name,
        };
        if (!state.ArgumentByKey.TryGetValue(key, out int number))
        {
            state.Arguments.Add(outerValue);
            number = state.Arguments.Count;
            state.ArgumentByKey.Add(key, number);
        }

        state.Saved.Add(new SavedExpr(node));
        node.Kind = ExprKind.Variable;
        node.Name = null;
        node.TableName = null;
        node.VarName = null;
        node.VarNumber = number;
        node.OuterAffinity = ExprCompiler.ExpressionAffinity(outerValue, state.Outer);
        node.OuterCollation = ExprCompiler.ColumnCollation(outerValue, state.Outer);
    }
}
