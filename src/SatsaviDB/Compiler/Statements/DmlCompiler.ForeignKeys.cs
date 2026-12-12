using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private const int ForeignKeyCursorBase = 150;

    private enum ParentLookupKind { Rowid, Index, Scan }

    private sealed class ParentKey
    {
        internal required TableInfo Parent { get; init; }
        internal required int[] Columns { get; init; }
        internal required ParentLookupKind Kind { get; init; }
        internal IndexInfo? Index { get; init; }
    }

    private sealed class ForeignKeyEmitter
    {
        private readonly VdbeBuilder _b;
        private readonly CompileContext _ctx;
        private readonly DatabaseSchema _schema;
        private int _nextCursor = ForeignKeyCursorBase;

        internal ForeignKeyEmitter(VdbeBuilder b, CompileContext ctx, DatabaseSchema schema)
        {
            _b = b;
            _ctx = ctx;
            _schema = schema;
        }

        private int NextCursor()
        {
            int cursor = _nextCursor++;
            _b.AllocCursor(cursor + 1);
            return cursor;
        }

        internal void EmitChildChecks(TableInfo child, int rowBase, IReadOnlyCollection<string>? changedColumns)
        {
            _nextCursor = ForeignKeyCursorBase;
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (changedColumns != null && !TouchesAny(child, foreignKey.ChildColumns, changedColumns))
                    continue;
                var parentKey = ResolveParentKey(child, foreignKey, _schema);
                int done = _b.MakeLabel();
                var keyRegs = new int[foreignKey.ChildColumns.Count];
                for (int i = 0; i < keyRegs.Length; i++)
                {
                    keyRegs[i] = rowBase + foreignKey.ChildColumns[i];
                    _b.AddOp2(Opcode.IsNull, keyRegs[i], done);
                }
                EmitParentLookup(parentKey, keyRegs, done);
                EmitViolation(child, foreignKey, parentKey, keyRegs, done);
                _b.ResolveLabel(done);
            }
        }

        internal void EmitParentRestrictChecks(TableInfo parent, int oldBase, int newBase, bool restrictOnly, bool onDelete,
            IReadOnlyCollection<string>? changedColumns)
        {
            _nextCursor = ForeignKeyCursorBase;
            foreach (var (child, foreignKey) in ReferencingForeignKeys(parent, _schema))
            {
                var action = onDelete ? foreignKey.OnDelete : foreignKey.OnUpdate;
                bool isRestrict = action == FkAction.Restrict;
                if (restrictOnly ? !isRestrict : isRestrict || !MayLeaveOrphans(child, action, onDelete))
                    continue;
                var parentKey = ResolveParentKey(child, foreignKey, _schema);
                if (changedColumns != null && !TouchesAny(parent, parentKey.Columns, changedColumns))
                    continue;

                int done = _b.MakeLabel();
                var oldKey = new int[parentKey.Columns.Length];
                for (int i = 0; i < oldKey.Length; i++)
                {
                    oldKey[i] = oldBase + parentKey.Columns[i];
                    _b.AddOp2(Opcode.IsNull, oldKey[i], done);
                }
                if (newBase > 0)
                    EmitJumpIfKeyUnchanged(oldKey, newBase, parentKey.Columns, done);
                int match = _b.MakeLabel();
                EmitChildScan(child, foreignKey, oldKey, match, done);
                _b.ResolveLabel(match);
                EmitViolation(child, foreignKey, parentKey, oldKey, done, isRestrict);
                _b.ResolveLabel(done);
            }
        }

        private bool MayLeaveOrphans(TableInfo child, FkAction action, bool onDelete)
            => action == FkAction.NoAction ||
               _schema.HasTriggerForTable(child, onDelete && action == FkAction.Cascade ? TriggerEvent.Delete : TriggerEvent.Update);

        internal void EmitParentActions(TableInfo parent, int oldBase, int newBase, bool onDelete,
            IReadOnlyCollection<string>? changedColumns)
        {
            foreach (var (child, foreignKey) in ReferencingForeignKeys(parent, _schema))
            {
                var action = onDelete ? foreignKey.OnDelete : foreignKey.OnUpdate;
                if (action is FkAction.NoAction or FkAction.Restrict)
                    continue;
                var parentKey = ResolveParentKey(child, foreignKey, _schema);
                if (changedColumns != null && !TouchesAny(parent, parentKey.Columns, changedColumns))
                    continue;

                string body = ActionSql(child, foreignKey, parentKey, action, onDelete);
                string when = onDelete ? string.Empty : KeyChangedSql(parentKey);
                string encoded = DatabaseSchema.KeyOf(parent) + "\x01" + when + "\x02" + body;
                _b.AddOp4Str(Opcode.VCallStmt, onDelete ? 0 : newBase, parent.Columns.Count, oldBase, encoded);
            }
        }

        private static bool TouchesAny(TableInfo table, IReadOnlyList<int> columns, IReadOnlyCollection<string> changed)
        {
            foreach (int column in columns)
            {
                if (column < 0 || column >= table.Columns.Count)
                    continue;
                foreach (string name in changed)
                {
                    if (SqlIdentifier.Equals(table.Columns[column].Name, name))
                        return true;
                }
            }

            return false;
        }

        private void EmitJumpIfKeyUnchanged(int[] oldKey, int newBase, int[] columns, int unchanged)
        {
            int changed = _b.MakeLabel();
            for (int i = 0; i < oldKey.Length; i++)
            {
                int next = _b.MakeLabel();
                _b.AddOp2(Opcode.IsNull, newBase + columns[i], changed);
                _b.AddOp3(Opcode.Ne, oldKey[i], changed, newBase + columns[i]);
                _b.ResolveLabel(next);
            }
            _b.AddOp2(Opcode.Goto, 0, unchanged);
            _b.ResolveLabel(changed);
        }

        private void EmitViolation(TableInfo child, ForeignKeyInfo foreignKey, ParentKey parentKey, int[] keyRegs, int done,
            bool isRestrict = false)
        {

            int key = _ctx.AllocTemp(keyRegs.Length);
            for (int i = 0; i < keyRegs.Length; i++)
                _b.AddOp2(Opcode.SCopy, keyRegs[i], key + i);
            int timing = isRestrict ? ForeignKeyTiming.Immediately
                : foreignKey.InitiallyDeferred ? ForeignKeyTiming.AtCommit : ForeignKeyTiming.AfterStatement;
            _b.AddOp4Str(Opcode.FkCheck, key, keyRegs.Length, timing, OrphanQuery(child, foreignKey, parentKey));
            _b.AddOp2(Opcode.Goto, 0, done);
        }

        private static string OrphanQuery(TableInfo child, ForeignKeyInfo foreignKey, ParentKey parentKey)
            => $"SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM {SqlTableName(parentKey.Parent)} WHERE {KeyMatchSql(parentKey.Parent, parentKey.Columns)}) " +
               $"AND EXISTS (SELECT 1 FROM {SqlTableName(child)} WHERE {KeyMatchSql(child, foreignKey.ChildColumns)})";

        private static string KeyMatchSql(TableInfo table, IReadOnlyList<int> columns)
        {
            var sql = new StringBuilder();
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0)
                    sql.Append(" AND ");
                sql.Append(SchemaSqlRewriter.QuoteIdentifier(table.Columns[columns[i]].Name)).Append(" = ?").Append(i + 1);
            }
            return sql.ToString();
        }

        private void EmitParentLookup(ParentKey parentKey, int[] keyRegs, int found)
        {
            int notFound = _b.MakeLabel();
            switch (parentKey.Kind)
            {
                case ParentLookupKind.Rowid:
                {
                    int cursor = NextCursor();
                    SchemaRouting.EmitOpenTable(_b, Opcode.OpenRead, cursor, parentKey.Parent.RootPage, parentKey.Parent);
                    int rowid = _ctx.AllocTemp();
                    _b.AddOp2(Opcode.SCopy, keyRegs[0], rowid);
                    _b.AddOp2(Opcode.MustBeInt, rowid, notFound);
                    _b.AddOp3(Opcode.Found, cursor, found, rowid);
                    break;
                }
                case ParentLookupKind.Index:
                {
                    var index = parentKey.Index!;
                    int cursor = NextCursor();
                    _b.AddOp4Str(Opcode.OpenIndex, cursor, 0, 0, index.Name);
                    int keyReg = _ctx.AllocTemp(index.Columns.Count + 1);
                    for (int k = 0; k < index.Columns.Count; k++)
                    {
                        int position = Array.IndexOf(parentKey.Columns, index.ColumnIndexes[k]);
                        _b.AddOp2(Opcode.SCopy, keyRegs[position], keyReg + k);
                    }
                    _b.AddOp4Int(Opcode.IdxConflict, cursor, found, keyReg, index.Columns.Count);
                    break;
                }
                default:
                    EmitTableScan(parentKey.Parent, parentKey.Columns, keyRegs, found, notFound);
                    break;
            }
            _b.ResolveLabel(notFound);
        }

        private void EmitChildScan(TableInfo child, ForeignKeyInfo foreignKey, int[] keyRegs, int match, int noMatch)
            => EmitTableScan(child, foreignKey.ChildColumns.ToArray(), keyRegs, match, noMatch);

        private void EmitTableScan(TableInfo table, int[] columns, int[] keyRegs, int match, int noMatch)
        {
            int cursor = NextCursor();
            SchemaRouting.EmitOpenTable(_b, Opcode.OpenRead, cursor, table.RootPage, table);
            _b.AddOp2(Opcode.Rewind, cursor, noMatch);
            int top = _b.Vdbe.NOp;
            int next = _b.MakeLabel();
            int value = _ctx.AllocTemp();
            for (int i = 0; i < columns.Length; i++)
            {
                ExprCompiler.EmitTableColumnRead(_b, cursor, columns[i], table, value);
                _b.AddOp2(Opcode.IsNull, value, next);
                _b.AddOp3(Opcode.Ne, keyRegs[i], next, value);
            }
            _b.AddOp2(Opcode.Goto, 0, match);
            _b.ResolveLabel(next);
            _b.AddOp2(Opcode.Next, cursor, top);
            _b.AddOp2(Opcode.Goto, 0, noMatch);
        }

        private static string ActionSql(TableInfo child, ForeignKeyInfo foreignKey, ParentKey parentKey, FkAction action, bool onDelete)
        {
            var sql = new StringBuilder();
            string childName = SqlTableName(child);
            if (action == FkAction.Cascade && onDelete)
            {
                sql.Append("DELETE FROM ").Append(childName);
            }
            else
            {
                sql.Append("UPDATE ").Append(childName).Append(" SET ");
                for (int i = 0; i < foreignKey.ChildColumns.Count; i++)
                {
                    if (i > 0)
                        sql.Append(", ");
                    var column = child.Columns[foreignKey.ChildColumns[i]];
                    sql.Append(SchemaSqlRewriter.QuoteIdentifier(column.Name)).Append(" = ");
                    if (action == FkAction.Cascade)
                        sql.Append("NEW.").Append(SchemaSqlRewriter.QuoteIdentifier(parentKey.Parent.Columns[parentKey.Columns[i]].Name));
                    else if (action == FkAction.SetDefault && column.DefaultExpr != null)
                        sql.Append(StatementSerializer.ExprToSql(column.DefaultExpr));
                    else
                        sql.Append("NULL");
                }
            }

            sql.Append(" WHERE ");
            for (int i = 0; i < foreignKey.ChildColumns.Count; i++)
            {
                if (i > 0)
                    sql.Append(" AND ");
                sql.Append(SchemaSqlRewriter.QuoteIdentifier(child.Columns[foreignKey.ChildColumns[i]].Name))
                    .Append(" = OLD.")
                    .Append(SchemaSqlRewriter.QuoteIdentifier(parentKey.Parent.Columns[parentKey.Columns[i]].Name));
            }

            return sql.ToString();
        }

        private static string KeyChangedSql(ParentKey parentKey)
        {
            var sql = new StringBuilder();
            for (int i = 0; i < parentKey.Columns.Length; i++)
            {
                if (i > 0)
                    sql.Append(" OR ");
                string name = SchemaSqlRewriter.QuoteIdentifier(parentKey.Parent.Columns[parentKey.Columns[i]].Name);
                sql.Append("OLD.").Append(name).Append(" IS NOT NEW.").Append(name);
            }

            return sql.ToString();
        }
    }

    private static IEnumerable<(TableInfo Child, ForeignKeyInfo ForeignKey)> ReferencingForeignKeys(TableInfo parent, DatabaseSchema schema)
    {
        foreach (var child in schema.AllTables())
        {
            if (!SqlIdentifier.Equals(child.Schema, parent.Schema))
                continue;
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (SqlIdentifier.Equals(foreignKey.ParentTable, parent.Name))
                    yield return (child, foreignKey);
            }
        }
    }

    private static ParentKey ResolveParentKey(TableInfo child, ForeignKeyInfo foreignKey, DatabaseSchema schema)
    {
        var parent = schema.FindTable(foreignKey.ParentTable, child.Schema)
            ?? throw new SatsaviException($"no such table: {child.Schema}.{foreignKey.ParentTable}");
        int[] columns;
        if (foreignKey.ParentColumns.Count == 0)
        {
            columns = parent.PrimaryKeyColumns.ToArray();
        }
        else
        {
            columns = new int[foreignKey.ParentColumns.Count];
            for (int i = 0; i < columns.Length; i++)
                columns[i] = parent.ColumnIndex(foreignKey.ParentColumns[i]);
        }

        if (columns.Length == 0 || columns.Length != foreignKey.ChildColumns.Count ||
            Array.IndexOf(columns, -1) >= 0 || foreignKey.ChildColumns.Contains(-1))
            throw ForeignKeyMismatch(child, parent);

        if (columns.Length == 1 && !parent.WithoutRowid && IsIntegerPrimaryKey(parent.Columns[columns[0]]))
            return new ParentKey { Parent = parent, Columns = columns, Kind = ParentLookupKind.Rowid };

        foreach (var index in schema.IndexesForTable(parent))
        {
            if (index.HasCollatedKeyColumns) continue;
            if (index.Unique && index.WhereExpr == null && SameColumns(index.ColumnIndexes, columns) &&
                !index.ColumnExprs.Exists(expression => expression != null))
                return new ParentKey { Parent = parent, Columns = columns, Kind = ParentLookupKind.Index, Index = index };
        }

        if (SameColumns(parent.PrimaryKeyColumns, columns))
            return new ParentKey { Parent = parent, Columns = columns, Kind = ParentLookupKind.Scan };
        throw ForeignKeyMismatch(child, parent);
    }

    private static bool SameColumns(IReadOnlyList<int> left, int[] right)
    {
        if (left.Count != right.Length)
            return false;
        foreach (int column in left)
        {
            if (Array.IndexOf(right, column) < 0)
                return false;
        }

        return true;
    }

    private static SatsaviException ForeignKeyMismatch(TableInfo child, TableInfo parent)
        => new($"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"");

    private static bool ForeignKeysApply(TableInfo table, DatabaseSchema schema)
        => schema.ForeignKeysEnabled && (table.ForeignKeys.Count > 0 || IsReferencedByForeignKey(table.Name, schema));

    internal static string ForeignKeyCheckQuery(DatabaseSchema schema, string? tableName)
    {
        var sql = new StringBuilder();
        foreach (var child in schema.AllTables())
        {
            if (tableName != null && !SqlIdentifier.Equals(child.Name, tableName))
                continue;
            for (int id = 0; id < child.ForeignKeys.Count; id++)
            {
                var foreignKey = child.ForeignKeys[child.ForeignKeys.Count - 1 - id];
                if (schema.FindTable(foreignKey.ParentTable, child.Schema) == null)
                {
                    if (sql.Length > 0)
                        sql.Append(" UNION ALL ");
                    sql.Append("SELECT ").Append(SqlText(child.Name)).Append(child.WithoutRowid ? ", NULL, " : ", r, ").Append(SqlText(foreignKey.ParentTable))
                        .Append(", ").Append(id).Append(" FROM ").Append(ChildKeySource(child, foreignKey)).Append(" WHERE k0 IS NOT NULL");
                    for (int i = 1; i < foreignKey.ChildColumns.Count; i++)
                        sql.Append(" AND k").Append(i).Append(" IS NOT NULL");
                    continue;
                }

                ParentKey parentKey;
                try
                {
                    parentKey = ResolveParentKey(child, foreignKey, schema);
                }
                catch (SatsaviException)
                {
                    continue;
                }

                if (sql.Length > 0)
                    sql.Append(" UNION ALL ");
                string source = ChildKeySource(child, foreignKey);
                sql.Append("SELECT ").Append(SqlText(child.Name)).Append(child.WithoutRowid ? ", NULL, " : ", r, ").Append(SqlText(foreignKey.ParentTable))
                    .Append(", ").Append(id).Append(" FROM ").Append(source).Append(" WHERE ");
                for (int i = 0; i < foreignKey.ChildColumns.Count; i++)
                    sql.Append('k').Append(i).Append(" IS NOT NULL AND ");
                sql.Append("r NOT IN (SELECT c.r FROM ").Append(source).Append(" AS c JOIN ")
                    .Append(SqlTableName(parentKey.Parent)).Append(" AS p ON ");
                for (int i = 0; i < foreignKey.ChildColumns.Count; i++)
                {
                    if (i > 0)
                        sql.Append(" AND ");
                    sql.Append("p.").Append(SchemaSqlRewriter.QuoteIdentifier(parentKey.Parent.Columns[parentKey.Columns[i]].Name))
                        .Append(" = c.k").Append(i);
                }
                sql.Append(')');
            }
        }

        return sql.ToString();
    }

    private static string ChildKeySource(TableInfo child, ForeignKeyInfo foreignKey)
    {
        var source = new StringBuilder("(SELECT rowid AS r");
        for (int i = 0; i < foreignKey.ChildColumns.Count; i++)
            source.Append(", ").Append(SchemaSqlRewriter.QuoteIdentifier(child.Columns[foreignKey.ChildColumns[i]].Name)).Append(" AS k").Append(i);
        return source.Append(" FROM ").Append(SqlTableName(child)).Append(')').ToString();
    }

    private static string SqlTableName(TableInfo table)
        => SchemaSqlRewriter.QuoteIdentifier(DatabaseSchema.IsMainSchema(table.Schema) ? "main" : table.Schema) + "." +
           SchemaSqlRewriter.QuoteIdentifier(table.Name);

    private static string SqlText(string value) => "'" + value.Replace("'", "''") + "'";
}
