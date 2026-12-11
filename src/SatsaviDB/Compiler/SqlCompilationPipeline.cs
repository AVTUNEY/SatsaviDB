using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

/// <summary>
/// Owns the parse-to-code-generation boundary. Runtime database attachment and
/// plan-cache policy remain connection responsibilities.
/// </summary>
internal static class SqlCompilationPipeline
{
    internal static SatsaviStatement Compile(
        string sqlToCompile,
        string originalSql,
        DatabaseSchema schema,
        StringInterningPool? stringPool,
        SatsaviResourceLimits resourceLimits,
        bool caseSensitiveLike,
        bool resolveNames = true)
    {
        Statement syntax = Parse(
            sqlToCompile, originalSql, stringPool, resourceLimits);
        if (resolveNames)
            NameResolver.Resolve(syntax, schema);
        return Generate(syntax, sqlToCompile, schema, stringPool, caseSensitiveLike);
    }

    internal static Statement Parse(
        string sqlToCompile,
        string originalSql,
        StringInterningPool? stringPool,
        SatsaviResourceLimits resourceLimits)
    {
        Statement syntax;
        try
        {
            syntax = new Parser(sqlToCompile, stringPool, resourceLimits).ParseOne();
        }
        catch (SatsaviParseException exception)
        {
            throw new SatsaviException(
                $"Parse error: {exception.Message}", exception.ResultCode);
        }

        syntax.OriginalSql = originalSql;
        return syntax;
    }

    internal static SatsaviStatement Generate(
        Statement syntax,
        string sqlToCompile,
        DatabaseSchema schema,
        StringInterningPool? stringPool,
        bool caseSensitiveLike)
    {
        SatsaviStatement statement = SqlStatementCompiler.Compile(
            syntax, schema, stringPool, caseSensitiveLike);
        statement.Vdbe.ZSql = sqlToCompile;
        return statement;
    }
}
