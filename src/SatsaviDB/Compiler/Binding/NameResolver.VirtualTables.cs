using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class NameResolver
{
    private void BindFtsInsertColumns(InsertStmt insert, TableInfo table)
    {
        if (insert.Columns != null || insert.DefaultValues)
            return;

        List<string> columns = FtsUserColumns(table);
        if (insert.Values != null)
        {
            foreach (List<Expr> row in insert.Values)
            {
                if (row.Count != columns.Count)
                {
                    Fail($"table {insert.Table} has {columns.Count} columns but {row.Count} values were supplied");
                    return;
                }
            }
        }
        insert.Columns = columns;
    }

    private void ExpandStarOverFtsTables(Select select, Scope parent)
    {
        if (!HasStarColumn(select.Columns))
            return;

        var ftsTables = new TableInfo?[select.From.Count];
        bool anyFts = false;
        for (int i = 0; i < select.From.Count; i++)
        {
            FromItem item = select.From[i];
            if (item.TableName == null || item.SubSelect != null || item.FuncName != null)
                continue;
            if (item.SchemaName == null && parent.FindCte(item.TableName) != null)
                continue;
            if (_schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsFts5: true } table)
            {
                ftsTables[i] = table;
                anyFts = true;
            }
        }
        if (!anyFts)
            return;

        var expanded = new List<ResultColumn>(select.Columns.Count + 4);
        foreach (ResultColumn column in select.Columns)
        {
            if (!IsStarColumn(column, out string? qualifier))
            {
                expanded.Add(column);
                continue;
            }

            for (int i = 0; i < select.From.Count; i++)
            {
                FromItem item = select.From[i];
                string? binding = item.Alias ?? item.TableName ?? item.FuncName;
                if (qualifier != null && !SqlIdentifier.Equals(binding, qualifier))
                    continue;

                if (ftsTables[i] is { } fts)
                {
                    foreach (string name in FtsUserColumns(fts))
                        expanded.Add(new ResultColumn { Expression = ColumnRef(binding, name), Alias = name });
                }
                else if (qualifier != null)
                {
                    expanded.Add(column);
                }
                else if (binding == null || item.JoinUsing != null || (item.Join & JoinType.Natural) != 0)
                {
                    return;
                }
                else
                {
                    expanded.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Star, TableName = binding } });
                }
            }
        }
        select.Columns = expanded;
    }

    private static List<string> FtsUserColumns(TableInfo table)
    {
        var columns = new List<string>(table.Columns.Count);
        for (int i = 1; i < table.Columns.Count; i++)
            columns.Add(table.Columns[i].Name);
        return columns;
    }

    private static bool HasStarColumn(List<ResultColumn> columns)
    {
        foreach (ResultColumn column in columns)
        {
            if (IsStarColumn(column, out _))
                return true;
        }
        return false;
    }

    private static bool IsStarColumn(ResultColumn column, out string? qualifier)
    {
        qualifier = column.TableStar ?? (column.Expression?.Kind == ExprKind.Star ? column.Expression.TableName : null);
        return column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;
    }

    private void ReadAsTableFunction(FromItem item, Scope parent)
    {
        if (item.TableName == null || item.SchemaName != null || !TableFunctions.IsKnown(item.TableName) ||
            parent.FindCte(item.TableName) != null || _schema.FindTable(item.TableName) != null)
            return;
        item.FuncName = item.TableName;
        item.FuncArgs = new List<Expr>();
        item.TableName = null;
    }
}
