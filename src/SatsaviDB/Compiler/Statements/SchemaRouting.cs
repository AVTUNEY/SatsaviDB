using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class SchemaRouting
{
    internal static string? DatabaseOperand(string? schema)
        => DatabaseSchema.IsMainSchema(schema) ? null : schema;

    internal static string TableTag(TableInfo table)
        => DatabaseSchema.KeyOf(table);

    internal static string MasterTag(string? schema)
        => DatabaseSchema.QualifiedKey(schema, CatalogWriter.MasterTable);

    internal static void EmitOpenTable(VdbeBuilder b, Opcode opcode, int cursor, int rootPage, TableInfo table)
    {
        if (DatabaseSchema.IsMainSchema(table.Schema))
            b.AddOp3(opcode, cursor, rootPage, 0);
        else
            b.AddOp4Str(opcode, cursor, rootPage, 0, TableTag(table));
    }

    internal static int EmitDatabaseOp(VdbeBuilder b, Opcode opcode, int p1, int p2, int p3, string? schema)
        => DatabaseOperand(schema) is { } database
            ? b.AddOp4Str(opcode, p1, p2, p3, database)
            : b.AddOp3(opcode, p1, p2, p3);
}
