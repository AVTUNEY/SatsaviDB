using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class SelectCompiler
{
    public static SatsaviStatement Compile(
        Statement statement,
        DatabaseSchema schema,
        StringInterningPool? pool = null,
        bool caseSensitiveLike = false) =>
        SqlStatementCompiler.Compile(statement, schema, pool, caseSensitiveLike);
}
