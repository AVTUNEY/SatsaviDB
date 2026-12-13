using System.Linq;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class TriggerCompiler
{
    internal static void Compile(CreateTriggerStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        bool temp = ct.Temp || DdlCompiler.IsTempSchema(ct.Schema);
        string targetSchema = DdlCompiler.CreationSchema(ct.Temp, ct.Schema, "trigger", schema);
        if (schema.TriggerExists(ct.Name, targetSchema))
        {
            if (!ct.IfNotExists)
                throw new SatsaviException($"trigger {ct.Name} already exists", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        string tableSchema = ct.TableSchema != null
            ? schema.HasSchema(ct.TableSchema) ? schema.CanonicalSchema(ct.TableSchema) : ct.TableSchema
            : temp ? schema.SearchSchemaOf(ct.Table) ?? targetSchema : targetSchema;
        if (!temp && !SqlIdentifier.Equals(tableSchema, targetSchema))
            throw new SatsaviException($"trigger {ct.Name} cannot reference objects in database {tableSchema}", ResultCode.Error);
        var table = schema.FindTable(ct.Table, tableSchema)
            ?? throw new SatsaviException($"no such table: {tableSchema}.{ct.Table}", ResultCode.Error);
        if (SqlIdentifier.Equals(table.Name, CatalogWriter.MasterTable))
            throw new SatsaviException("cannot create trigger on system table", ResultCode.Error);
        if (table.IsView && ct.Timing != TriggerTiming.InsteadOf)
            throw new SatsaviException(
                $"cannot create {(ct.Timing == TriggerTiming.Before ? "BEFORE" : "AFTER")} trigger on view: {ct.Table}",
                ResultCode.Error);
        if (!table.IsView && ct.Timing == TriggerTiming.InsteadOf)
            throw new SatsaviException($"cannot create INSTEAD OF trigger on table: {ct.Table}", ResultCode.Error);
        if (ct.OriginalSql == null)
            throw new SatsaviException("CREATE TRIGGER requires its source text", ResultCode.Error);

        DefinitionRules.CheckTrigger(ct);
        string sql = SchemaSqlRewriter.CatalogStatementText(ct.OriginalSql);
        var trigger = SchemaObjectFactory.CreateTrigger(ct, sql, targetSchema, table.Schema);
        trigger.Table = table.Name;

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.InsertRow(b, 0, "trigger", ct.Name, table.Name, 0, sql, targetSchema);
        CatalogWriter.EmitSchemaCookieIncrement(b, targetSchema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
        schema.AddTrigger(trigger);
    }

    internal static void Compile(DropTriggerStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        var trigger = dt.Schema != null && !schema.HasSchema(dt.Schema)
            ? null
            : schema.FindTrigger(dt.Name, dt.Schema ?? "main");
        if (trigger == null)
        {
            if (!dt.IfExists)
                throw new SatsaviException(
                    $"no such trigger: {(dt.Schema == null ? dt.Name : dt.Schema + "." + dt.Name)}", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.DeleteRow(b, 0, "trigger", CatalogWriter.NameOf(trigger), trigger.Schema);
        CatalogWriter.EmitSchemaCookieIncrement(b, trigger.Schema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
        schema.DropTrigger(trigger.Name, trigger.Schema);
    }

    private const string IgnoreRowCall = "RAISE(IGNORE";

    internal static void EmitTriggers(TableInfo table, TriggerEvent evt, TriggerTiming timing,
        DatabaseSchema schema, VdbeBuilder b, int ignoredRowLabel,
        int newRowBase = 0, int nCols = 0, int oldRowBase = 0,
        IReadOnlyList<string>? updatedCols = null, ConflictClause conflict = ConflictClause.None,
        int newRowidReg = 0, int oldRowidReg = 0)
    {
        bool suppliesRowid = !table.IsView && !table.WithoutRowid && SchemaObjectFactory.RowidAliasColumn(table) < 0 &&
                             schema.TriggersForTable(table, evt, timing, updatedCols).Any(MentionsRowid);
        if (suppliesRowid)
        {
            newRowBase = EmitRowWithRowid(b, newRowBase, nCols, newRowidReg);
            oldRowBase = EmitRowWithRowid(b, oldRowBase, nCols, oldRowidReg);
            nCols++;
        }

        foreach (var trig in schema.TriggersForTable(table, evt, timing, updatedCols))
        {
            string whenSql = trig.When != null ? StatementSerializer.ExprToSql(trig.When) : "";
            string programKey = trig.Schema + "." + trig.Name + "\x03";
            bool mayIgnoreRow = false;
            for (int i = 0; i < trig.Body.Count; i++)
            {
                string sql = SqlWithConflict(trig.Body[i], conflict);
                mayIgnoreRow |= sql.Contains(IgnoreRowCall, StringComparison.Ordinal);
                string encoded = programKey + DatabaseSchema.KeyOf(table) + "\x01" + whenSql + "\x02" + sql;
                int addr = b.AddOp4Str(Opcode.VCallStmt, newRowBase, nCols, oldRowBase, encoded);
                b.Vdbe.AOp[addr].P5 = TriggerStatementFlags(i, trig.Body.Count);
            }

            if (mayIgnoreRow)
                b.AddOp2(Opcode.IfTriggerIgnoredRow, 0, ignoredRowLabel);
        }
    }

    private static bool MentionsRowid(TriggerInfo trigger)
        => trigger.Sql is { } sql && (SchemaSqlRewriter.ContainsName(sql, "rowid") ||
                                      SchemaSqlRewriter.ContainsName(sql, "_rowid_") ||
                                      SchemaSqlRewriter.ContainsName(sql, "oid"));

    private static int EmitRowWithRowid(VdbeBuilder b, int rowBase, int columnCount, int rowidReg)
    {
        if (rowBase <= 0)
            return rowBase;
        int row = b.AllocReg(columnCount + 1);
        for (int i = 0; i < columnCount; i++)
            b.AddOp2(Opcode.SCopy, rowBase + i, row + i);
        if (rowidReg > 0)
            b.AddOp2(Opcode.SCopy, rowidReg, row + columnCount);
        else
            b.AddOp2(Opcode.Integer, -1, row + columnCount);
        return row;
    }

    private static string SqlWithConflict(Statement statement, ConflictClause conflict)
    {
        if (conflict == ConflictClause.None || statement is not (InsertStmt or UpdateStmt))
            return StatementSerializer.ToSql(statement);
        ConflictClause own = ConflictOf(statement, conflict);
        try
        {
            return StatementSerializer.ToSql(statement);
        }
        finally
        {
            ConflictOf(statement, own);
        }
    }

    private static ConflictClause ConflictOf(Statement statement, ConflictClause replacement)
    {
        ConflictClause previous;
        if (statement is InsertStmt insert)
            (previous, insert.OnConflict) = (insert.OnConflict, replacement);
        else
            (previous, ((UpdateStmt)statement).OnConflict) = (((UpdateStmt)statement).OnConflict, replacement);
        return previous;
    }

    private static ushort TriggerStatementFlags(int index, int count)
    {
        ushort flags = VdbeOpFlags.TriggerStatement;
        if (index == 0)
            flags |= VdbeOpFlags.TriggerProgramStart;
        if (index == count - 1)
            flags |= VdbeOpFlags.TriggerProgramEnd;
        return flags;
    }
}
