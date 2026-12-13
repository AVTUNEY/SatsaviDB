using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Storage;

internal static class CatalogRecord
{
    private const int TypeColumn = 0;
    private const int RootPageColumn = 3;
    private const int SqlColumn = 4;

    internal static uint StoredTree(ReadOnlySpan<byte> record)
    {
        Mem[] fields = PersistentIndexStore.DecodeRecord(record);
        if (fields.Length <= SqlColumn || (fields[RootPageColumn].Flags & MemFlags.Int) == 0)
            return 0;
        long root = fields[RootPageColumn].I;
        string type = Text(fields[TypeColumn]);
        bool stored = SqlIdentifier.Equals(type, "index") ||
            (SqlIdentifier.Equals(type, "table") && !IsVirtualTable(Text(fields[SqlColumn])));
        return stored && root > 0 ? checked((uint)root) : 0;
    }

    internal static byte[] WithRootPage(ReadOnlySpan<byte> record, uint rootPage)
    {
        Mem[] fields = PersistentIndexStore.DecodeRecord(record);
        fields[RootPageColumn].SetInt64(rootPage);
        return PersistentIndexStore.EncodeRecord(fields);
    }

    internal static bool IsVirtualTable(string sql)
    {
        var tokenizer = new Tokenizer(sql);
        return tokenizer.Next().Type == TokenType.Create && tokenizer.Next().Type == TokenType.Virtual2;
    }

    private static string Text(in Mem field)
        => (field.Flags & MemFlags.Str) != 0 && field.Z != null
            ? Encoding.UTF8.GetString(field.Z, 0, field.N)
            : string.Empty;
}
