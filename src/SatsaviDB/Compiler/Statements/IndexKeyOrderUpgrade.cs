using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class IndexKeyOrderUpgrade
{
    internal static bool IsPending(DatabaseSchema schema, string schemaName)
        => schema.IndexKeyOrderOf(schemaName) == IndexKeyOrder.Legacy;

    internal static bool HasIndexes(DatabaseSchema schema, string schemaName)
        => schema.IndexesInSchema(schemaName).Any();

    internal static void AdoptForNewIndex(IndexInfo index, TableInfo table)
    {
        index.UseKeyOrder(IndexKeyOrder.Collated);
        index.ReapplyColumns(table);
    }

    internal static void Emit(VdbeBuilder b, DatabaseSchema schema, string schemaName)
    {
        int done = b.MakeLabel();
        b.AddOp4Str(Opcode.UpgradeIndexKeyOrder, 0, done, 0, schemaName);
        foreach (var index in schema.IndexesInSchema(schemaName).ToArray())
        {
            var table = schema.TableOf(index);
            if (table != null && index.RootPage > 0)
                MetadataCompiler.EmitIndexRebuild(table, index, b, schema);
        }

        CatalogWriter.EmitMinimumFileFormat(b, FileFormatVersion.CollatedIndexOrder, schemaName);
        CatalogWriter.EmitSchemaCookieIncrement(b, schemaName);
        b.ResolveLabel(done);
    }
}
