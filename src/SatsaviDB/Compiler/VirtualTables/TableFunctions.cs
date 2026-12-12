using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class TableFunctions
{
    private const string PragmaPrefix = "pragma_";

    private static readonly Dictionary<string, string[]> PragmaColumns = new(SqlIdentifier.Comparer)
    {
        ["table_info"] = ["cid", "name", "type", "notnull", "dflt_value", "pk"],
        ["table_xinfo"] = ["cid", "name", "type", "notnull", "dflt_value", "pk", "hidden"],
        ["table_list"] = ["schema", "name", "type", "ncol", "wr", "strict"],
        ["index_list"] = ["seq", "name", "unique", "origin", "partial"],
        ["index_info"] = ["seqno", "cid", "name"],
        ["index_xinfo"] = ["seqno", "cid", "name", "desc", "coll", "key"],
        ["foreign_key_list"] = ["id", "seq", "table", "from", "to", "on_update", "on_delete", "match"],
        ["foreign_key_check"] = ["table", "rowid", "parent", "fkid"],
        ["database_list"] = ["seq", "name", "file"],
        ["collation_list"] = ["seq", "name"],
        ["function_list"] = ["name", "builtin", "type", "enc", "narg", "flags"],
        ["compile_options"] = ["compile_options"],
        ["integrity_check"] = ["integrity_check"],
        ["quick_check"] = ["quick_check"],
        ["application_id"] = ["application_id"],
        ["cache_size"] = ["cache_size"],
        ["encoding"] = ["encoding"],
        ["foreign_keys"] = ["foreign_keys"],
        ["freelist_count"] = ["freelist_count"],
        ["journal_mode"] = ["journal_mode"],
        ["max_page_count"] = ["max_page_count"],
        ["page_count"] = ["page_count"],
        ["page_size"] = ["page_size"],
        ["schema_version"] = ["schema_version"],
        ["synchronous"] = ["synchronous"],
        ["user_version"] = ["user_version"],
    };

    internal static bool IsKnown(string name)
        => IsPragma(name) || SqlIdentifier.ToLowerAscii(name) is "json_each" or "json_tree" or "jsonb_each" or "jsonb_tree" or "generate_series";

    internal static bool IsPragma(string name) => ColumnsOfPragma(name) != null;

    internal static string[]? ColumnsOfPragma(string name)
        => name.StartsWith(PragmaPrefix, StringComparison.OrdinalIgnoreCase)
            ? PragmaColumns.GetValueOrDefault(name[PragmaPrefix.Length..])
            : null;

    internal static string PragmaStatement(string name, string? argument, string? schema)
    {
        string prefix = schema == null ? "" : StatementSerializer.QuoteIdentifier(schema) + ".";
        string suffix = argument == null ? "" : "('" + argument.Replace("'", "''", StringComparison.Ordinal) + "')";
        return $"PRAGMA {prefix}{name[PragmaPrefix.Length..]}{suffix}";
    }
}
