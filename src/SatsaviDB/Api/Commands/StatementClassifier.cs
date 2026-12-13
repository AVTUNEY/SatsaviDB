using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

[Flags]
internal enum StatementTraits : byte
{
    None = 0,
    Classified = 1,
    DataWrite = 2,
    SchemaWrite = 4,
    PlanAffecting = 8,
    Pragma = 16,
    MultiStatement = 32,
}

internal static class StatementClassifier
{
    internal static StatementTraits Classify(string sql)
    {
        int start = SqlTextScanner.SkipTrivia(sql, 0);
        if (start >= sql.Length)
            return StatementTraits.Classified;
        StatementTraits traits = ClassifyKeyword(SqlTextScanner.ReadWord(sql, start), out bool needsParse);
        bool multiStatement = HasFurtherStatement(sql, start);
        if (needsParse || multiStatement)
            traits = ClassifyParsed(sql, traits);
        if (multiStatement)
            traits |= StatementTraits.MultiStatement;
        return traits | StatementTraits.Classified;
    }

    internal static bool RequiresWriter(StatementTraits traits)
        => (traits & (StatementTraits.DataWrite | StatementTraits.SchemaWrite)) != 0;

    internal static bool UsesTransientWriterLease(StatementTraits traits)
        => (traits & (StatementTraits.DataWrite | StatementTraits.SchemaWrite)) == StatementTraits.DataWrite;

    private static StatementTraits ClassifyKeyword(ReadOnlySpan<char> word, out bool needsParse)
    {
        needsParse = false;
        if (Is(word, "INSERT") || Is(word, "REPLACE") || Is(word, "UPDATE") || Is(word, "DELETE"))
            return StatementTraits.DataWrite;
        if (Is(word, "CREATE") || Is(word, "DROP") || Is(word, "ALTER"))
            return StatementTraits.SchemaWrite | StatementTraits.PlanAffecting;
        if (Is(word, "ANALYZE") || Is(word, "REINDEX"))
            return StatementTraits.SchemaWrite | StatementTraits.PlanAffecting;
        if (Is(word, "PRAGMA"))
        {
            needsParse = true;
            return StatementTraits.Pragma | StatementTraits.PlanAffecting;
        }
        needsParse = Is(word, "WITH") || Is(word, "VACUUM");
        return StatementTraits.None;
    }

    private static bool HasFurtherStatement(string sql, int start)
    {
        int end = SqlTextScanner.FindStatementEnd(sql, start);
        while (end < sql.Length)
        {
            int next = SqlTextScanner.SkipTrivia(sql, end + 1);
            if (next >= sql.Length)
                return false;
            if (sql[next] != ';')
                return true;
            end = next;
        }
        return false;
    }

    private static StatementTraits ClassifyParsed(string sql, StatementTraits fallback)
    {
        List<Statement> statements;
        try
        {
            statements = new Parser(sql).ParseAll();
        }
        catch (SatsaviParseException)
        {
            return fallback;
        }
        catch (SatsaviException)
        {
            return fallback;
        }

        StatementTraits traits = StatementTraits.None;
        foreach (Statement statement in statements)
            traits |= ClassifyStatement(statement);
        return traits;
    }

    internal static StatementTraits ClassifyStatement(Statement statement) => statement switch
    {
        InsertStmt or UpdateStmt or DeleteStmt => StatementTraits.DataWrite,
        CreateTableStmt or DropTableStmt or CreateIndexStmt or DropIndexStmt or AlterTableStmt or
            CreateVirtualTableStmt or CreateTriggerStmt or DropTriggerStmt or
            AnalyzeStmt or ReindexStmt or VacuumStmt { IntoFile: null }
            => StatementTraits.SchemaWrite | StatementTraits.PlanAffecting,
        PragmaStmt pragma when WritesDatabase(pragma)
            => StatementTraits.SchemaWrite | StatementTraits.Pragma | StatementTraits.PlanAffecting,
        PragmaStmt => StatementTraits.Pragma | StatementTraits.PlanAffecting,
        _ => StatementTraits.None,
    };

    private static bool WritesDatabase(PragmaStmt pragma)
        => SqlIdentifier.Equals(pragma.Name, "optimize") ||
           (pragma.Value != null && (SqlIdentifier.Equals(pragma.Name, "user_version") ||
                                     SqlIdentifier.Equals(pragma.Name, "application_id") ||
                                     SqlIdentifier.Equals(pragma.Name, "schema_version")));

    private static bool Is(ReadOnlySpan<char> word, string keyword)
        => word.Equals(keyword, StringComparison.OrdinalIgnoreCase);
}
