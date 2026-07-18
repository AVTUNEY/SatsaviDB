using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

/// <summary>
/// Compatibility facade for compiling a parsed SQL statement.
/// SELECT code generation is owned by the physical compiler pipeline.
/// </summary>
internal static class SelectCompiler
{
    public static SatsaviStatement Compile(
        Statement statement,
        DatabaseSchema schema,
        StringInterningPool? pool = null,
        bool caseSensitiveLike = false) =>
        SqlStatementCompiler.Compile(statement, schema, pool, caseSensitiveLike);
}
