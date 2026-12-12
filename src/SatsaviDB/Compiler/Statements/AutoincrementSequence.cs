using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class AutoincrementSequence
{
    internal const string TableName = SchemaTableNames.Sequence;
    private const string CreateSql = "CREATE TABLE " + TableName + "(name,seq)";

    internal static bool IsSequenceTable(string name)
        => string.Equals(name, TableName, StringComparison.OrdinalIgnoreCase);

    internal static TableInfo? Find(DatabaseSchema schema)
        => schema.FindTableInSchema(TableName, "main");

    internal static void ValidateDefinition(TableInfo table)
    {
        if (!table.Autoincrement)
            return;
        if (table.WithoutRowid)
            throw new SatsaviException("AUTOINCREMENT not allowed on WITHOUT ROWID tables");
        foreach (var column in table.Columns)
        {
            if (column.Autoincrement &&
                (!column.PrimaryKey || !PhysicalSelectCompiler.IsIntegerPrimaryKey(column) ||
                 table.PrimaryKeyColumns.Count != 1))
                throw new SatsaviException("AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY");
        }
    }

    internal static TableInfo? EmitCreateIfMissing(VdbeBuilder b, DatabaseSchema schema)
    {
        if (Find(schema) != null)
            return null;
        var definition = (CreateTableStmt)new Parser(CreateSql).ParseOne();
        var table = SchemaObjectFactory.CreateTable(definition, schema, CreateSql);
        int rootReg = b.AllocReg(1);
        b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, TableName);
        CatalogWriter.InsertRow(b, 0, "table", TableName, TableName, rootReg, CreateSql);
        return table;
    }

    internal static void EmitLoad(VdbeBuilder b, TableInfo sequence, int cursor, string tableName, int nameReg, int rowidReg)
    {
        int seqReg = nameReg + 1;
        int valueReg = b.AllocReg(1);
        b.AllocCursor(cursor + 1);
        b.AddOp3(Opcode.OpenWrite, cursor, sequence.RootPage, 0);
        b.AddOp4Str(Opcode.String8, 0, nameReg, 0, tableName);
        b.AddOp2(Opcode.Integer, 0, seqReg);
        b.AddOp2(Opcode.Null, 0, rowidReg);
        int end = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, end);
        int top = b.Vdbe.NOp;
        int next = b.MakeLabel();
        b.AddOp3(Opcode.Column, cursor, 0, valueReg);
        b.AddOp3(Opcode.Ne, nameReg, next, valueReg);
        b.AddOp3(Opcode.Column, cursor, 1, seqReg);
        b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        b.AddOp2(Opcode.Goto, 0, end);
        b.ResolveLabel(next);
        b.AddOp2(Opcode.Next, cursor, top);
        b.ResolveLabel(end);
    }

    internal static void EmitStore(VdbeBuilder b, int cursor, int nameReg, int rowidReg)
    {
        int recordReg = b.AllocReg(1);
        int known = b.MakeLabel();
        b.AddOp2(Opcode.NotNull, rowidReg, known);
        b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);
        b.ResolveLabel(known);
        b.AddOp3(Opcode.MakeRecord, nameReg, 2, recordReg);
        b.AddOp3(Opcode.Insert, cursor, recordReg, rowidReg);
    }

    internal static void EmitDeleteOrRename(VdbeBuilder b, TableInfo sequence, int cursor, string tableName, string? newName)
    {
        int nameReg = b.AllocReg(2);
        int rowidReg = b.AllocReg(1);
        EmitLoad(b, sequence, cursor, tableName, nameReg, rowidReg);
        int done = b.MakeLabel();
        b.AddOp2(Opcode.IsNull, rowidReg, done);
        b.AddOp3(Opcode.NotExists, cursor, done, rowidReg);
        if (newName == null)
        {
            b.AddOp2(Opcode.Delete, cursor, 0);
        }
        else
        {
            b.AddOp4Str(Opcode.String8, 0, nameReg, 0, newName);
            EmitStore(b, cursor, nameReg, rowidReg);
        }
        b.ResolveLabel(done);
    }
}
