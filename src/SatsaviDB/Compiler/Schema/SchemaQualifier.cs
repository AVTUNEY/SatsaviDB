namespace SatsaviDB.Compiler;

internal static class SchemaQualifier
{
    internal static void Qualify(Statement statement, string schema)
    {
        var ctes = new List<string>();
        switch (statement)
        {
            case Select select:
                QualifySelect(select, schema, ctes);
                break;
            case InsertStmt insert:
                QualifyInsert(insert, schema, ctes);
                break;
            case UpdateStmt update:
                QualifyUpdate(update, schema, ctes);
                break;
            case DeleteStmt delete:
                QualifyDelete(delete, schema, ctes);
                break;
        }
    }

    internal static void QualifyExpression(Expr? expression, string schema)
        => QualifyExpr(expression, schema, new List<string>());

    private static void QualifyInsert(InsertStmt insert, string schema, List<string> ctes)
    {
        int mark = AddCtes(insert.Ctes, schema, ctes);
        insert.Schema ??= schema;
        QualifySelect(insert.SelectSource, schema, ctes);
        if (insert.Values != null)
        {
            foreach (var row in insert.Values)
                QualifyExprs(row, schema, ctes);
        }
        QualifyExpr(insert.UpsertConflictWhere, schema, ctes);
        QualifyExpr(insert.UpsertDoUpdateWhere, schema, ctes);
        if (insert.UpsertSetClauses != null)
        {
            foreach (var (_, value) in insert.UpsertSetClauses)
                QualifyExpr(value, schema, ctes);
        }
        QualifyResultColumns(insert.Returning, schema, ctes);
        ctes.RemoveRange(mark, ctes.Count - mark);
    }

    private static void QualifyUpdate(UpdateStmt update, string schema, List<string> ctes)
    {
        int mark = AddCtes(update.Ctes, schema, ctes);
        update.Schema ??= schema;
        foreach (var (_, value) in update.Sets)
            QualifyExpr(value, schema, ctes);
        QualifyFromItems(update.From, schema, ctes);
        QualifyExpr(update.Where, schema, ctes);
        QualifyOrderBy(update.OrderBy, schema, ctes);
        QualifyExpr(update.Limit, schema, ctes);
        QualifyExpr(update.Offset, schema, ctes);
        QualifyResultColumns(update.Returning, schema, ctes);
        ctes.RemoveRange(mark, ctes.Count - mark);
    }

    private static void QualifyDelete(DeleteStmt delete, string schema, List<string> ctes)
    {
        int mark = AddCtes(delete.Ctes, schema, ctes);
        delete.Schema ??= schema;
        QualifyExpr(delete.Where, schema, ctes);
        QualifyOrderBy(delete.OrderBy, schema, ctes);
        QualifyExpr(delete.Limit, schema, ctes);
        QualifyExpr(delete.Offset, schema, ctes);
        QualifyResultColumns(delete.Returning, schema, ctes);
        ctes.RemoveRange(mark, ctes.Count - mark);
    }

    private static void QualifySelect(Select? select, string schema, List<string> ctes)
    {
        if (select == null)
            return;
        int mark = ctes.Count;
        for (var current = select; current != null; current = current.Prior)
        {
            if (current.Ctes != null)
            {
                foreach (var cte in current.Ctes)
                    ctes.Add(cte.Name);
            }
        }
        for (var current = select; current != null; current = current.Prior)
        {
            if (current.Ctes != null)
            {
                foreach (var cte in current.Ctes)
                    QualifySelect(cte.Body, schema, ctes);
            }
            QualifyResultColumns(current.Columns, schema, ctes);
            QualifyFromItems(current.From, schema, ctes);
            QualifyExpr(current.Where, schema, ctes);
            QualifyExprs(current.GroupBy, schema, ctes);
            QualifyExpr(current.Having, schema, ctes);
            QualifyOrderBy(current.OrderBy, schema, ctes);
            QualifyExpr(current.Limit, schema, ctes);
            QualifyExpr(current.Offset, schema, ctes);
            if (current.WindowDefs != null)
            {
                foreach (var (_, spec) in current.WindowDefs)
                    QualifyWindow(spec, schema, ctes);
            }
        }
        ctes.RemoveRange(mark, ctes.Count - mark);
    }

    private static int AddCtes(List<CteDefinition>? definitions, string schema, List<string> ctes)
    {
        int mark = ctes.Count;
        if (definitions == null)
            return mark;
        foreach (var cte in definitions)
            ctes.Add(cte.Name);
        foreach (var cte in definitions)
            QualifySelect(cte.Body, schema, ctes);
        return mark;
    }

    private static void QualifyFromItems(List<FromItem>? items, string schema, List<string> ctes)
    {
        if (items == null)
            return;
        foreach (var item in items)
        {
            if (item.TableName != null && item.SchemaName == null && item.SubSelect == null &&
                item.FuncName == null && item.ValuesList == null && !IsCte(item.TableName, ctes))
                item.SchemaName = schema;
            QualifySelect(item.SubSelect, schema, ctes);
            QualifyExpr(item.JoinOn, schema, ctes);
            QualifyExprs(item.FuncArgs, schema, ctes);
            if (item.ValuesList != null)
            {
                foreach (var row in item.ValuesList)
                    QualifyExprs(row, schema, ctes);
            }
        }
    }

    private static bool IsCte(string name, List<string> ctes)
    {
        foreach (string cte in ctes)
        {
            if (string.Equals(cte, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void QualifyResultColumns(List<ResultColumn>? columns, string schema, List<string> ctes)
    {
        if (columns == null)
            return;
        foreach (var column in columns)
            QualifyExpr(column.Expression, schema, ctes);
    }

    private static void QualifyOrderBy(List<OrderByItem>? items, string schema, List<string> ctes)
    {
        if (items == null)
            return;
        foreach (var item in items)
            QualifyExpr(item.Expr, schema, ctes);
    }

    private static void QualifyWindow(WindowSpec? spec, string schema, List<string> ctes)
    {
        if (spec == null)
            return;
        QualifyExprs(spec.PartitionBy, schema, ctes);
        QualifyOrderBy(spec.OrderBy, schema, ctes);
        QualifyExpr(spec.FrameStartOffset, schema, ctes);
        QualifyExpr(spec.FrameEndOffset, schema, ctes);
    }

    private static void QualifyExprs(List<Expr>? expressions, string schema, List<string> ctes)
    {
        if (expressions == null)
            return;
        foreach (var expression in expressions)
            QualifyExpr(expression, schema, ctes);
    }

    private static void QualifyExpr(Expr? expression, string schema, List<string> ctes)
    {
        if (expression == null)
            return;
        QualifySelect(expression.SubSelect, schema, ctes);
        QualifyExprs(expression.Args, schema, ctes);
        QualifyExpr(expression.LeftExpr, schema, ctes);
        QualifyExpr(expression.Filter, schema, ctes);
        QualifyWindow(expression.Over, schema, ctes);
    }
}
