using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DdlCompiler
{
    private sealed class AlterPlan
    {
        public readonly List<(string Type, string Name, string NewName, string NewTableName, string Sql)> CatalogUpdates = new();
        public readonly List<Action> SchemaChanges = new();

        public void Update(string type, string name, string newName, string newTableName, string sql)
            => CatalogUpdates.Add((type, name, newName, newTableName, sql));
    }

    private static void CompileAlterTable(AlterTableStmt alt, VdbeBuilder b, DatabaseSchema schema)
    {
        var table = alt.Schema != null && !schema.HasSchema(alt.Schema)
            ? null
            : schema.FindTable(alt.Table, alt.Schema ?? "main");
        if (table == null)
            throw new SatsaviException(alt.Schema == null
                ? $"no such table: {alt.Table}"
                : $"no such table: {alt.Schema}.{alt.Table}", ResultCode.Error);
        if (SqlIdentifier.Equals(table.Name, CatalogWriter.MasterTable) ||
            AutoincrementSequence.IsSequenceTable(table.Name))
            throw new SatsaviException($"table {table.Name} may not be altered", ResultCode.Error);
        if (table.IsFts5 || table.IsFts5Vocab || table.IsRTree)
            throw new SatsaviException($"virtual table {table.Name} may not be altered", ResultCode.Error);
        if (table.IsView && alt.Action != AlterAction.Rename)
            throw new SatsaviException($"cannot modify {table.Name} because it is a view", ResultCode.Error);
        if (table.Sql == null)
            throw new SatsaviException($"table {table.Name} has no stored definition", ResultCode.Error);

        var plan = new AlterPlan();
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        switch (alt.Action)
        {
            case AlterAction.Rename:
                PlanRenameTable(table, alt.NewTableName!, schema, plan);
                break;
            case AlterAction.RenameColumn:
                PlanRenameColumn(table, alt.OldColumnName!, alt.NewColumnName!, schema, plan);
                break;
            case AlterAction.AddColumn:
                PlanAddColumn(table, alt, schema, plan, b);
                break;
            case AlterAction.DropColumn:
                PlanDropColumn(table, alt.DropColumnName!, schema, plan, b);
                break;
            case AlterAction.DropConstraint:
                PlanDropConstraint(table, alt.ConstraintName, schema, plan);
                break;
            case AlterAction.AlterColumnDropNotNull:
                PlanColumnNotNull(table, alt.AlterColumnName!, setNotNull: false, schema, plan);
                break;
            case AlterAction.AlterColumnSetNotNull:
                PlanColumnNotNull(table, alt.AlterColumnName!, setNotNull: true, schema, plan);
                break;
            case AlterAction.AddConstraintCheck:
                PlanAddCheck(table, alt, schema, plan);
                break;
        }

        foreach (var (type, name, newName, newTableName, sql) in plan.CatalogUpdates)
            CatalogWriter.UpdateRow(b, 0, type, name, newName, newTableName, sql, table.Schema);
        if (alt.Action == AlterAction.Rename && table.Autoincrement && AutoincrementSequence.Find(schema, table.Schema) is { } sequence)
            AutoincrementSequence.EmitDeleteOrRename(b, sequence, 3, CatalogWriter.NameOf(table), alt.NewTableName!);
        CatalogWriter.EmitSchemaCookieIncrement(b, table.Schema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);

        foreach (var change in plan.SchemaChanges)
            change();
    }

    private static void PlanRenameTable(TableInfo table, string newName, DatabaseSchema schema, AlterPlan plan)
    {
        string oldName = table.Name;
        if (schema.FindTable(newName, table.Schema) != null || schema.FindIndex(newName, table.Schema) != null)
            throw new SatsaviException(
                $"there is already another table or index with this name: {newName}", ResultCode.Error);

        string tableSql = SchemaSqlRewriter.RenameTableReferences(
            SchemaSqlRewriter.RenameObjectName(table.Sql!, newName), oldName, newName);
        string kind = table.IsView ? "view" : "table";
        var renamedTable = RebuildTable(table, tableSql, schema, kind);
        renamedTable.Name = newName;
        renamedTable.CatalogName = null;
        plan.Update(kind, CatalogWriter.NameOf(table), newName, newName, tableSql);
        if (table.RowidRule == RowidAliasRule.IntegerPrimaryKey)
            plan.Update(CatalogWriter.RowidRuleRowType, CatalogWriter.NameOf(table), newName, newName,
                CatalogWriter.RowidRuleRowSql);

        var indexes = new List<IndexInfo>(schema.IndexesForTable(table));
        var indexSql = new List<(IndexInfo Index, string Sql)>();
        foreach (var index in indexes)
        {
            if (index.Sql == null)
                continue;
            string sql = SchemaSqlRewriter.RenameTableReferences(index.Sql, oldName, newName);
            ParseSchemaStatement(sql, "index", index.Name);
            plan.Update("index", CatalogWriter.NameOf(index), CatalogWriter.NameOf(index), newName, sql);
            indexSql.Add((index, sql));
        }

        var triggers = new List<(TriggerInfo Current, TriggerInfo Replacement)>();
        foreach (var trigger in TriggersInSchema(schema, table.Schema))
        {
            bool onTable = SqlIdentifier.Equals(trigger.Table, oldName);
            if (trigger.Sql == null || (!onTable && !SchemaSqlRewriter.ReferencesTable(trigger.Sql, oldName)))
                continue;
            string sql = SchemaSqlRewriter.RenameTableReferences(trigger.Sql, oldName, newName);
            var replacement = RebuildTrigger(trigger, sql);
            plan.Update("trigger", CatalogWriter.NameOf(trigger), CatalogWriter.NameOf(trigger),
                onTable ? newName : trigger.Table, sql);
            triggers.Add((trigger, replacement));
        }

        var dependents = new List<(TableInfo Current, string Sql, string Kind)>();
        foreach (var other in TablesInSchema(schema, table.Schema))
        {
            if (ReferenceEquals(other, table) || other.Sql == null || other.IsFts5 || other.IsFts5Vocab || other.IsRTree)
                continue;
            if (!SchemaSqlRewriter.ReferencesTable(other.Sql, oldName))
                continue;
            string sql = SchemaSqlRewriter.RenameTableReferences(other.Sql, oldName, newName);
            string otherKind = other.IsView ? "view" : "table";
            ParseSchemaStatement(sql, otherKind, other.Name);
            dependents.Add((other, sql, otherKind));
            plan.Update(otherKind, CatalogWriter.NameOf(other), CatalogWriter.NameOf(other), other.Name, sql);
        }

        plan.SchemaChanges.Add(() =>
        {
            schema.RenameTable(table, newName);
            schema.ReplaceTable(table, renamedTable);
            foreach (var (index, sql) in indexSql)
            {
                index.Sql = sql;
                index.TableName = newName;
            }

            foreach (var (current, replacement) in triggers)
                schema.ReplaceTrigger(current, replacement);
            foreach (var (current, sql, kind) in dependents)
                schema.ReplaceTable(current, RebuildTable(current, sql, schema, kind));
        });
    }

    private static void PlanRenameColumn(
        TableInfo table, string oldColumn, string newColumn, DatabaseSchema schema, AlterPlan plan)
    {
        var column = table.FindColumn(oldColumn)
            ?? throw new SatsaviException($"no such column: \"{oldColumn}\"", ResultCode.Error);
        if (table.FindColumn(newColumn) != null &&
            !SqlIdentifier.Equals(oldColumn, newColumn))
            throw new SatsaviException($"duplicate column name: {newColumn}", ResultCode.Error);

        string tableName = table.Name;
        string tableSql = SchemaSqlRewriter.RenameColumnInTableDefinition(table.Sql!, tableName, column.Name, newColumn);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");
        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), tableName, tableSql);

        var indexUpdates = new List<(IndexInfo Index, CreateIndexStmt? Definition, string? Sql)>();
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.Sql == null)
            {
                indexUpdates.Add((index, null, null));
                continue;
            }

            string sql = SchemaSqlRewriter.RenameColumnInIndex(index.Sql, column.Name, newColumn);
            var definition = (CreateIndexStmt)ParseSchemaStatement(sql, "index", index.Name);
            plan.Update("index", CatalogWriter.NameOf(index), CatalogWriter.NameOf(index), tableName, sql);
            indexUpdates.Add((index, definition, sql));
        }

        var triggers = new List<(TriggerInfo Current, TriggerInfo Replacement)>();
        foreach (var trigger in TriggersInSchema(schema, table.Schema))
        {
            if (trigger.Sql == null)
                continue;
            bool onTable = SqlIdentifier.Equals(trigger.Table, tableName);
            string sql = SchemaSqlRewriter.RenameColumnUses(trigger.Sql, tableName, column.Name, newColumn, onTable,
                NameResolver.FindColumnUses(ParseSchemaStatement(trigger.Sql, "trigger", trigger.Name), table, column.Name, schema));
            if (sql == trigger.Sql)
                continue;
            triggers.Add((trigger, RebuildTrigger(trigger, sql)));
            plan.Update("trigger", CatalogWriter.NameOf(trigger), CatalogWriter.NameOf(trigger), trigger.Table, sql);
        }

        var dependents = new List<(TableInfo Current, string Sql, string Kind)>();
        foreach (var other in TablesInSchema(schema, table.Schema))
        {
            if (ReferenceEquals(other, table) || other.Sql == null || other.IsFts5 || other.IsFts5Vocab || other.IsRTree)
                continue;
            string sql = other.IsView
                ? SchemaSqlRewriter.RenameColumnUses(other.Sql, tableName, column.Name, newColumn, triggerOnTable: false,
                    NameResolver.FindColumnUses(ParseSchemaStatement(other.Sql, "view", other.Name), table, column.Name, schema))
                : SchemaSqlRewriter.RenameReferencedColumn(other.Sql, tableName, column.Name, newColumn);
            if (sql == other.Sql)
                continue;
            string kind = other.IsView ? "view" : "table";
            ParseSchemaStatement(sql, kind, other.Name);
            dependents.Add((other, sql, kind));
            plan.Update(kind, CatalogWriter.NameOf(other), CatalogWriter.NameOf(other), other.Name, sql);
        }

        string oldName = column.Name;
        plan.SchemaChanges.Add(() =>
        {
            schema.ReplaceTable(table, rebuilt);
            foreach (var (index, definition, sql) in indexUpdates)
            {
                if (definition != null)
                {
                    index.Sql = sql;
                    ApplyIndexDefinition(index, definition, rebuilt);
                }
                else
                {
                    for (int i = 0; i < index.Columns.Count; i++)
                    {
                        if (SqlIdentifier.Equals(index.Columns[i], oldName))
                            index.Columns[i] = newColumn;
                    }
                }
            }

            foreach (var (current, replacement) in triggers)
                schema.ReplaceTrigger(current, replacement);
            foreach (var (current, sql, kind) in dependents)
                schema.ReplaceTable(current, RebuildTable(current, sql, schema, kind));
        });
    }

    private static void PlanAddColumn(TableInfo table, AlterTableStmt alt, DatabaseSchema schema, AlterPlan plan, VdbeBuilder b)
    {
        var definition = alt.NewColumn!;
        if (table.FindColumn(definition.Name) != null)
            throw new SatsaviException($"duplicate column name: {definition.Name}", ResultCode.Error);
        KnownCollations.Require(definition.Collation);
        if (definition.PrimaryKey)
            throw new SatsaviException("Cannot add a PRIMARY KEY column", ResultCode.Error);
        if (definition.Unique)
            throw new SatsaviException("Cannot add a UNIQUE column", ResultCode.Error);
        if (definition.IsGenerated && definition.IsStored)
            throw new SatsaviException("cannot add a STORED column", ResultCode.Error);
        if (definition.NotNull && !definition.IsGenerated &&
            (definition.DefaultExpr == null || definition.DefaultExpr.Kind == ExprKind.Lit_Null))
            EmitFailIfTableHasRows(b, table, "Cannot add a NOT NULL column with default value NULL");

        string columnText = alt.OriginalSql != null
            ? SchemaSqlRewriter.TextAfter(alt.OriginalSql, FindAddedDefinitionStart) ?? DescribeColumn(definition)
            : DescribeColumn(definition);
        string tableSql = SchemaSqlRewriter.AppendDefinition(table.Sql!, columnText);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");
        var added = rebuilt.Columns[^1];
        DefinitionRules.CheckGeneratedColumn(rebuilt, added);
        NameResolver.CheckTableDefinition(rebuilt, schema);
        if (added.DefaultExpr != null && !IsStoredDefault(added.DefaultExpr))
            EmitFailIfTableHasRows(b, table, "Cannot add a column with non-constant default");
        if (schema.ForeignKeysEnabled && definition.FkTable != null && added.DefaultExpr is { Kind: not ExprKind.Lit_Null })
            EmitFailIfTableHasRows(b, table, "Cannot add a REFERENCES column with non-NULL default value");
        if (definition.CheckExpr != null || (added.IsGenerated && added.NotNull))
            DmlCompiler.EmitConstraintCheckOfStoredRows(table, rebuilt, schema, b);
        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), table.Name, tableSql);
        plan.SchemaChanges.Add(() => schema.ReplaceTable(table, rebuilt));
    }

    private static bool IsStoredDefault(Expr value) => value.Kind switch
    {
        ExprKind.Function or ExprKind.Binary => false,
        _ => (value.LeftExpr == null || IsStoredDefault(value.LeftExpr)) &&
             (value.Args == null || value.Args.TrueForAll(IsStoredDefault)),
    };

    private static void PlanDropColumn(
        TableInfo table, string dropColName, DatabaseSchema schema, AlterPlan plan, VdbeBuilder b)
    {
        int dropIdx = table.ColumnIndex(dropColName);
        if (dropIdx < 0)
            throw new SatsaviException($"no such column: \"{dropColName}\"");
        if (table.Columns.Count == 1)
            throw new SatsaviException($"cannot drop column \"{dropColName}\": it is the only column");

        var dropCol = table.Columns[dropIdx];
        if (dropCol.PrimaryKey || table.PkColumnIndex == dropIdx)
            throw new SatsaviException($"cannot drop column \"{dropColName}\": it is part of the PRIMARY KEY");

        var referencingIndexes = schema.IndexesForTable(table)
            .Where(ix => ix.Columns.Any(c => SqlIdentifier.Equals(c, dropColName)) ||
                         (ix.Sql != null && ix.ColumnExprs.Any(e => e != null) &&
                          SchemaSqlRewriter.ContainsName(ix.Sql, dropColName)))
            .ToList();
        if (referencingIndexes.Count > 0)
            throw new SatsaviException(
                $"cannot drop column \"{dropColName}\": used in index \"{referencingIndexes[0].Name}\"");

        bool usedInFk = table.ForeignKeys.Any(fk => fk.LocalColIndex == dropIdx) ||
            TablesInSchema(schema, table.Schema).Any(t2 => t2.ForeignKeys.Any(fk2 =>
                SqlIdentifier.Equals(fk2.ParentTable, table.Name) &&
                SqlIdentifier.Equals(fk2.ParentColName, dropColName)));
        if (usedInFk)
            throw new SatsaviException($"cannot drop column \"{dropColName}\": used in a foreign key constraint");

        if (table.Columns.Any(c => c.IsGenerated && c.GeneratedExpr != null &&
                                   ExprReferencesColumn(c.GeneratedExpr, dropColName)))
            throw new SatsaviException($"cannot drop column \"{dropColName}\": used in a generated column expression");

        if (table.CheckExprs.Any(ce => ExprReferencesColumn(ce, dropColName)))
            throw new SatsaviException($"cannot drop column \"{dropColName}\": used in a CHECK constraint");

        foreach (var trigger in TriggersInSchema(schema, table.Schema))
        {
            bool onTable = SqlIdentifier.Equals(trigger.Table, table.Name);
            if (trigger.Sql != null && (onTable || SchemaSqlRewriter.ReferencesTable(trigger.Sql, table.Name)) &&
                SchemaSqlRewriter.ContainsName(trigger.Sql, dropColName))
                throw new SatsaviException($"error in trigger {trigger.Name}: no such column: {dropColName}", ResultCode.Error);
        }

        foreach (var view in TablesInSchema(schema, table.Schema))
        {
            if (view.IsView && view.Sql != null && SchemaSqlRewriter.ReferencesTable(view.Sql, table.Name) &&
                SchemaSqlRewriter.ContainsName(view.Sql, dropColName))
                throw new SatsaviException($"error in view {view.Name}: no such column: {dropColName}", ResultCode.Error);
        }

        string tableSql = SchemaSqlRewriter.RemoveColumnDefinition(table.Sql!, dropCol.Name);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");
        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), table.Name, tableSql);

        int oldColCount = table.Columns.Count;
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        int newColCount = oldColCount - 1;
        int rdCur = 0, wrCur = 1;
        b.AllocCursor(2);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, rdCur, rootPage, table);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenWrite, wrCur, rootPage, table);
        int colBase = b.AllocReg(Math.Max(newColCount, 1));
        int rowidReg = b.AllocReg(1);
        int recReg = b.AllocReg(1);
        int endLbl = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, rdCur, endLbl);
        int loopTop = b.Vdbe.NOp;
        int target = 0;
        for (int column = 0; column < oldColCount; column++)
        {
            if (column == dropIdx)
                continue;
            b.AddOp3(Opcode.Column, rdCur, column, colBase + target);
            target++;
        }

        b.AddOp2(Opcode.Rowid, rdCur, rowidReg);
        b.AddOp3(Opcode.MakeRecord, colBase, Math.Max(newColCount, 1), recReg);
        b.AddOp3(Opcode.Insert, wrCur, recReg, rowidReg);
        b.AddOp2(Opcode.Next, rdCur, loopTop);
        b.ResolveLabel(endLbl);
        b.AddOp1(Opcode.Close, rdCur);
        b.AddOp1(Opcode.Close, wrCur);

        plan.SchemaChanges.Add(() =>
        {
            schema.ReplaceTable(table, rebuilt);
            RemapIndexColumns(schema, rebuilt);
        });
    }

    private static void PlanDropConstraint(TableInfo table, string? constraintName, DatabaseSchema schema, AlterPlan plan)
    {
        if (constraintName == null ||
            !table.CheckExprs.Any(e => SqlIdentifier.Equals(e.Alias, constraintName)))
            throw new SatsaviException($"no such constraint: {constraintName}", ResultCode.Error);

        string tableSql = SchemaSqlRewriter.RemoveCheckConstraint(table.Sql!, constraintName);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");
        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), table.Name, tableSql);
        plan.SchemaChanges.Add(() => schema.ReplaceTable(table, rebuilt));
    }

    private static void PlanColumnNotNull(
        TableInfo table, string columnName, bool setNotNull, DatabaseSchema schema, AlterPlan plan)
    {
        var column = table.FindColumn(columnName)
            ?? throw new SatsaviException($"no such column: {columnName}");
        if (column.NotNull == setNotNull)
            return;

        string tableSql = setNotNull
            ? SchemaSqlRewriter.AppendToColumnDefinition(table.Sql!, column.Name, "NOT NULL")
            : SchemaSqlRewriter.RemoveNotNull(table.Sql!, column.Name);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");
        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), table.Name, tableSql);
        plan.SchemaChanges.Add(() => schema.ReplaceTable(table, rebuilt));
    }

    private static void PlanAddCheck(
        TableInfo table, AlterTableStmt alt, DatabaseSchema schema, AlterPlan plan)
    {
        string? constraintText = alt.OriginalSql != null
            ? SchemaSqlRewriter.TextAfter(alt.OriginalSql, FindAddedConstraintStart)
            : null;
        constraintText ??= (alt.ConstraintName != null
            ? $"CONSTRAINT {SchemaSqlRewriter.QuoteIdentifier(alt.ConstraintName)} "
            : string.Empty) + $"CHECK({StatementSerializer.ExprToSql(alt.AddCheckExpr!)})";
        string tableSql = SchemaSqlRewriter.AppendDefinition(table.Sql!, constraintText);
        var rebuilt = RebuildTable(table, tableSql, schema, "table");

        plan.Update("table", CatalogWriter.NameOf(table), CatalogWriter.NameOf(table), table.Name, tableSql);
        plan.SchemaChanges.Add(() => schema.ReplaceTable(table, rebuilt));
    }

    private static void EmitFailIfTableHasRows(VdbeBuilder b, TableInfo table, string message)
    {
        const int cursor = 3;
        b.AllocCursor(cursor + 1);
        int emptyLabel = b.MakeLabel();
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, table.RootPage > 0 ? table.RootPage : 1, table);
        b.AddOp2(Opcode.Rewind, cursor, emptyLabel);
        b.AddOp4Str(Opcode.Halt, 1, 0, 0, message);
        b.ResolveLabel(emptyLabel);
        b.AddOp1(Opcode.Close, cursor);
    }

    private static int FindAddedDefinitionStart(List<SqlToken> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.Add || SchemaSqlRewriter.IsName(tokens[i], "add"))
            {
                int next = i + 1;
                if (next < tokens.Count && (tokens[next].Type == TokenType.Column || SchemaSqlRewriter.IsName(tokens[next], "column")))
                    next++;
                return next;
            }
        }

        return -1;
    }

    private static int FindAddedConstraintStart(List<SqlToken> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.Add || SchemaSqlRewriter.IsName(tokens[i], "add"))
                return i + 1;
        }

        return -1;
    }

    private static string DescribeColumn(ColumnDef definition)
    {
        string text = SchemaSqlRewriter.QuoteIdentifier(definition.Name);
        if (definition.TypeName != null)
            text += " " + definition.TypeName;
        if (definition.NotNull)
            text += " NOT NULL";
        if (definition.DefaultExpr != null)
            text += " DEFAULT (" + StatementSerializer.ExprToSql(definition.DefaultExpr) + ")";
        return text;
    }

    private static Statement ParseSchemaStatement(string sql, string kind, string name)
    {
        try
        {
            return new Parser(sql).ParseOne();
        }
        catch (SatsaviParseException exception)
        {
            throw new SatsaviException($"error in {kind} {name}: {exception.Message}", ResultCode.Error);
        }
    }

    private static TableInfo RebuildTable(TableInfo current, string sql, DatabaseSchema schema, string kind)
    {
        if (ParseSchemaStatement(sql, kind, current.Name) is not CreateTableStmt definition)
            throw new SatsaviException($"error in {kind} {current.Name}: not a CREATE statement", ResultCode.Error);
        definition.Schema = current.Schema;
        var rebuilt = SchemaObjectFactory.CreateTable(definition, schema, sql, current.RowidRule);
        rebuilt.Name = current.Name;
        rebuilt.Schema = current.Schema;
        rebuilt.RootPage = current.RootPage;
        rebuilt.CatalogName = current.CatalogName;
        rebuilt.Statistics = current.Statistics;
        return rebuilt;
    }

    private static TriggerInfo RebuildTrigger(TriggerInfo current, string sql)
    {
        if (ParseSchemaStatement(sql, "trigger", current.Name) is not CreateTriggerStmt definition)
            throw new SatsaviException($"error in trigger {current.Name}: not a CREATE TRIGGER statement", ResultCode.Error);
        var rebuilt = SchemaObjectFactory.CreateTrigger(definition, sql, current.Schema);
        rebuilt.Name = current.Name;
        rebuilt.CatalogName = current.CatalogName;
        rebuilt.TableSchema = current.TableSchema;
        return rebuilt;
    }

    private static List<TriggerInfo> TriggersInSchema(DatabaseSchema schema, string schemaName)
        => schema.AllTriggers()
            .Where(trigger => SqlIdentifier.Equals(trigger.Schema, schemaName))
            .ToList();

    private static List<TableInfo> TablesInSchema(DatabaseSchema schema, string schemaName)
        => schema.AllTables()
            .Where(table => SqlIdentifier.Equals(table.Schema, schemaName))
            .ToList();

    internal static void ApplyIndexDefinition(IndexInfo index, CreateIndexStmt definition, TableInfo table)
    {
        index.ClearColumns();
        foreach (var column in definition.Columns)
            index.TryAddIndexedColumn(table, column);

        index.WhereExpr = definition.Where;
    }

    private static void RemapIndexColumns(DatabaseSchema schema, TableInfo table)
    {
        foreach (var index in schema.IndexesForTable(table))
        {
            for (int i = 0; i < index.Columns.Count; i++)
            {
                if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                    continue;
                int position = table.ColumnIndex(index.Columns[i]);
                if (position >= 0)
                    index.ColumnIndexes[i] = position;
            }
        }
    }
}
