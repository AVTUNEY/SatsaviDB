using SatsaviDB.Execution;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class CatalogWriter
{
    internal const string MasterTable = "satsavi_master";
    internal const string RowidRuleRowType = "satsavi_rowid_rule";
    internal const string RowidRuleRowSql = "INTEGER PRIMARY KEY";
    private const int TypeColumn = 0;
    private const int NameColumn = 1;
    private const int RootPageColumn = 3;

    internal static void InsertRow(
        VdbeBuilder b, int cursor, string type, string name, string tableName, int rootPageRegister, string sql,
        string? schema = null)
    {
        int baseReg = b.AllocReg(5);
        int recordReg = b.AllocReg(1);
        int rowidReg = b.AllocReg(1);
        b.AllocCursor(cursor + 1);
        b.AddOp4Str(Opcode.String8, 0, baseReg, 0, type);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 1, 0, name);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 2, 0, tableName);
        if (rootPageRegister > 0)
            b.AddOp2(Opcode.IntCopy, rootPageRegister, baseReg + 3);
        else
            b.AddOp2(Opcode.Integer, 0, baseReg + 3);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 4, 0, sql);
        if (string.Equals(type, RowidRuleRowType, StringComparison.Ordinal))
            EmitMinimumFileFormat(b, FileFormatVersion.IntegerPrimaryKeyRowidRule, schema);
        else if (RequiresTriggerAndVirtualTableFormat(type, sql))
            EmitMinimumFileFormat(b, FileFormatVersion.TriggersAndVirtualTables, schema);
        b.AddOp4Str(Opcode.OpenWrite, cursor, 1, 0, SchemaRouting.MasterTag(schema));
        b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);
        b.AddOp3(Opcode.MakeRecord, baseReg, 5, recordReg);
        b.AddOp3(Opcode.Insert, cursor, recordReg, rowidReg);
        b.AddOp1(Opcode.Close, cursor);
    }

    internal static void InsertRowidRuleRow(VdbeBuilder b, int cursor, string tableName, string? schema = null)
        => InsertRow(b, cursor, RowidRuleRowType, tableName, tableName, 0, RowidRuleRowSql, schema);

    internal static void DeleteRow(VdbeBuilder b, int cursor, string type, string name, string? schema = null)
    {
        int keyReg = b.AllocReg(4);
        int endLabel = b.MakeLabel();
        int nextLabel = b.MakeLabel();
        b.AllocCursor(cursor + 1);
        b.AddOp4Str(Opcode.OpenWrite, cursor, 1, 0, SchemaRouting.MasterTag(schema));
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        EmitRowMatch(b, cursor, type, name, keyReg, nextLabel);
        b.AddOp1(Opcode.Delete, cursor);
        b.AddOp2(Opcode.Goto, 0, endLabel);
        b.ResolveLabel(nextLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp1(Opcode.Close, cursor);
    }

    internal static void UpdateRow(
        VdbeBuilder b, int cursor, string type, string name, string newName, string newTableName, string newSql,
        string? schema = null)
    {
        int keyReg = b.AllocReg(4);
        int baseReg = b.AllocReg(5);
        int recordReg = b.AllocReg(1);
        int rowidReg = b.AllocReg(1);
        int endLabel = b.MakeLabel();
        int nextLabel = b.MakeLabel();
        b.AllocCursor(cursor + 1);
        b.AddOp4Str(Opcode.OpenWrite, cursor, 1, 0, SchemaRouting.MasterTag(schema));
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        EmitRowMatch(b, cursor, type, name, keyReg, nextLabel);
        b.AddOp4Str(Opcode.String8, 0, baseReg, 0, type);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 1, 0, newName);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 2, 0, newTableName);
        b.AddOp3(Opcode.Column, cursor, RootPageColumn, baseReg + 3);
        b.AddOp4Str(Opcode.String8, 0, baseReg + 4, 0, newSql);
        b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        b.AddOp3(Opcode.MakeRecord, baseReg, 5, recordReg);
        int insertAddr = b.AddOp3(Opcode.Insert, cursor, recordReg, rowidReg);
        b.Vdbe.AOp[insertAddr].P5 = VdbeOpFlags.InsertUseCurrentPosition;
        b.AddOp2(Opcode.Goto, 0, endLabel);
        b.ResolveLabel(nextLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp1(Opcode.Close, cursor);
    }

    internal static void EmitSchemaCookieIncrement(VdbeBuilder b, string? schema = null)
    {
        int cookie = b.AllocReg(1);
        SchemaRouting.EmitDatabaseOp(b, Opcode.ReadCookie, 0, cookie, 1, schema);
        b.AddOp2(Opcode.AddImm, cookie, 1);
        SchemaRouting.EmitDatabaseOp(b, Opcode.SetCookie, 0, cookie, 1, schema);
    }

    private static bool RequiresTriggerAndVirtualTableFormat(string type, string sql)
        => SqlIdentifier.Equals(type, "trigger") ||
            sql.StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase);

    internal static void EmitMinimumFileFormat(VdbeBuilder b, int minimumFormat, string? schema)
    {
        int current = b.AllocReg(2);
        int required = current + 1;
        int done = b.MakeLabel();
        SchemaRouting.EmitDatabaseOp(b, Opcode.ReadCookie, 0, current, BTreeConstants.FileFormat, schema);
        b.AddOp2(Opcode.Integer, minimumFormat, required);
        b.AddOp3(Opcode.Ge, current, done, required);
        SchemaRouting.EmitDatabaseOp(b, Opcode.SetCookie, 0, required, BTreeConstants.FileFormat, schema);
        b.ResolveLabel(done);
    }

    internal static string NameOf(TableInfo table) => table.CatalogName ?? table.Name;

    internal static string NameOf(IndexInfo index) => index.CatalogName ?? index.Name;

    internal static string NameOf(TriggerInfo trigger) => trigger.CatalogName ?? trigger.Name;

    private static void EmitRowMatch(VdbeBuilder b, int cursor, string type, string name, int keyReg, int nextLabel)
    {
        b.AddOp4Str(Opcode.String8, 0, keyReg, 0, name);
        b.AddOp3(Opcode.Column, cursor, NameColumn, keyReg + 1);
        b.AddOp3(Opcode.Ne, keyReg, nextLabel, keyReg + 1);
        b.AddOp4Str(Opcode.String8, 0, keyReg + 2, 0, type);
        b.AddOp3(Opcode.Column, cursor, TypeColumn, keyReg + 3);
        b.AddOp3(Opcode.Ne, keyReg + 2, nextLabel, keyReg + 3);
    }
}
