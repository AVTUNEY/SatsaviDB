using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class DefinitionRules
{
    private const string ReservedPrefix = "sqlite_";

    private static readonly HashSet<string> VolatileFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "random", "randomblob", "changes", "total_changes", "last_insert_rowid", "sqlite_version", "sqlite_source_id",
        "current_date", "current_time", "current_timestamp",
    };

    internal static void CheckName(string name)
    {
        if (name.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase))
            throw new SatsaviException($"object name reserved for internal use: {name}");
    }

    internal static void CheckTable(CreateTableStmt statement, TableInfo table)
    {
        CheckPrimaryKey(statement);
        if (statement.Columns.TrueForAll(static column => column.IsGenerated))
            throw new SatsaviException("must have at least one non-generated column");
        foreach (ColumnInfo column in table.Columns)
            CheckGeneratedColumn(table, column);
        CheckForeignKeys(statement);
    }

    internal static void CheckGeneratedColumn(TableInfo table, ColumnInfo column)
    {
        if (!column.IsGenerated)
            return;
        if (column.DefaultExpr != null)
            throw new SatsaviException("cannot use DEFAULT on a generated column");
        if (column.PrimaryKey || table.PrimaryKeyColumns.Contains(column.Index))
            throw new SatsaviException("generated columns cannot be part of the PRIMARY KEY");
        CheckStoredExpression(column.GeneratedExpr, "generated columns");
        CheckGeneratedColumnCycle(table, column, []);
    }

    internal static void CheckIndex(CreateIndexStmt statement)
    {
        CheckName(statement.Index);
        foreach (IndexedColumn column in statement.Columns)
            CheckStoredExpression(column.Expr, "index expressions");
        CheckStoredExpression(statement.Where, "partial index WHERE clauses");
    }

    internal static void CheckTrigger(CreateTriggerStmt statement)
    {
        CheckName(statement.Name);
        if (SchemaSqlRewriter.Tokenize(statement.OriginalSql!).Exists(static token => token.Type == TokenType.Variable))
            throw new SatsaviException("trigger cannot use variables");
        foreach (Statement body in statement.Body)
        {
            string? schema = body switch
            {
                InsertStmt insert => insert.Schema,
                UpdateStmt update => update.Schema,
                DeleteStmt delete => delete.Schema,
                _ => null,
            };
            if (schema != null)
                throw new SatsaviException("qualified table names are not allowed on INSERT, UPDATE, and DELETE statements within triggers");
        }
    }

    internal static void CheckExpression(Expr? expression, string place)
    {
        Visit(expression, part =>
        {
            if (part.SubSelect != null)
                throw new SatsaviException($"subqueries prohibited in {place}");
            if (part.Kind == ExprKind.Variable)
                throw new SatsaviException($"parameters prohibited in {place}");
            if (part.Over != null)
                throw new SatsaviException($"misuse of window function {part.Name?.ToLowerInvariant()}()");
        });
        AggregatePlacement.RejectAggregates(expression, static name => $"misuse of aggregate function {name}()");
    }

    private static void CheckStoredExpression(Expr? expression, string place)
    {
        CheckExpression(expression, place);
        Visit(expression, part =>
        {
            if (part.Kind == ExprKind.Function && part.Name != null && VolatileFunctions.Contains(part.Name))
                throw new SatsaviException($"non-deterministic functions prohibited in {place}");
        });
    }

    private static void CheckPrimaryKey(CreateTableStmt statement)
    {
        int keys = 0;
        foreach (ColumnDef column in statement.Columns)
            keys += column.PrimaryKey ? 1 : 0;
        foreach (TableConstraint constraint in statement.Constraints)
            keys += constraint.Type == TableConstraint.Kind.PrimaryKey ? 1 : 0;
        if (keys > 1)
            throw new SatsaviException($"table \"{statement.Table}\" has more than one primary key");
        if (keys == 0 && statement.WithoutRowId)
            throw new SatsaviException($"PRIMARY KEY missing on table {statement.Table}");
    }

    private static void CheckForeignKeys(CreateTableStmt statement)
    {
        foreach (TableConstraint constraint in statement.Constraints)
        {
            if (constraint.Type != TableConstraint.Kind.ForeignKey)
                continue;
            if (constraint.FkColumns != null && constraint.FkColumns.Count != constraint.Columns.Count)
                throw new SatsaviException("number of columns in foreign key does not match the number of columns in the referenced table");
            foreach (string name in constraint.Columns)
            {
                if (!statement.Columns.Exists(column => SqlIdentifier.Equals(column.Name, name)))
                    throw new SatsaviException($"unknown column \"{name}\" in foreign key definition");
            }
        }
    }

    private static void CheckGeneratedColumnCycle(TableInfo table, ColumnInfo column, HashSet<int> openColumns)
    {
        if (!column.IsGenerated)
            return;
        if (!openColumns.Add(column.Index))
            throw new SatsaviException($"generated column loop on \"{column.Name}\"");
        Visit(column.GeneratedExpr, part =>
        {
            int dependency = part is { Kind: ExprKind.Column, Name: not null } ? table.ColumnIndex(part.Name) : -1;
            if (dependency >= 0)
                CheckGeneratedColumnCycle(table, table.Columns[dependency], openColumns);
        });
        openColumns.Remove(column.Index);
    }

    private static void Visit(Expr? expression, Action<Expr> visit)
    {
        if (expression == null)
            return;
        visit(expression);
        Visit(expression.LeftExpr, visit);
        Visit(expression.Filter, visit);
        foreach (Expr argument in expression.Args ?? [])
            Visit(argument, visit);
    }
}
