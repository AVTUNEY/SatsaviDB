using Xunit;

namespace SatsaviDB.Tests;

public sealed class FtsSearchDifferentialTests
{
    private static readonly string[] Documents =
    [
        "INSERT INTO f VALUES ('Running fast', 'The quick brown fox runs; relational databases run.')",
        "INSERT INTO f VALUES ('run', 'happiness e-mail don''t under_score café Été 42')",
        "INSERT INTO f VALUES ('fox, fox. Fox: the fox', NULL)",
        "INSERT INTO f VALUES (42, 1.5)",
        "INSERT INTO f VALUES ('catalog of cats', 'quick cats and a quick catalog. Sentence two: data data data')",
    ];

    private static void Same(string tokenizer, params string[] statements)
        => SqliteScriptDifferential.AssertSameTranscript([$"CREATE VIRTUAL TABLE f USING fts5(title, body{tokenizer})", .. Documents, .. statements]);

    [Theory]
    [InlineData("")]
    [InlineData(", tokenize = 'porter'")]
    [InlineData(", tokenize = 'porter ascii'")]
    [InlineData(", tokenize = \"unicode61 remove_diacritics 0 tokenchars '-_'\"")]
    [InlineData(", tokenize = \"ascii separators 'x'\"")]
    [InlineData(", tokenize = 'trigram'")]
    [InlineData(", tokenize = 'trigram case_sensitive 1'")]
    public void Tokenizers_FindTheSameRows(string tokenizer)
        => Same(tokenizer, [.. new[] { "run", "runs", "RUNNING", "relation*", "cafe", "\"été\"", "\"e-mail\"", "\"don't\"", "under_score", "score", "42", "\"1.5\"", "fo", "\"fox\"", "cat*", "databases" }
            .Select(static query => $"SELECT rowid, typeof(title), typeof(body), highlight(f, 1, '[', ']') FROM f WHERE f MATCH '{query.Replace("'", "''", StringComparison.Ordinal)}'")]);

    [Theory]
    [InlineData("quick fox")]
    [InlineData("quick AND fox OR run NOT fast")]
    [InlineData("\"brown fox\"")]
    [InlineData("brown + fo*")]
    [InlineData("^fox")]
    [InlineData("^ \"the quick\"")]
    [InlineData("NEAR(quick runs)")]
    [InlineData("NEAR(quick runs, 1)")]
    [InlineData("NEAR(data \"quick catalog\" cat*, 5)")]
    [InlineData("title : fox")]
    [InlineData("- title : fox")]
    [InlineData("{title body} : (fox OR cats)")]
    [InlineData("body : NEAR(fox runs)")]
    [InlineData("and")]
    [InlineData("\"...\" fox")]
    [InlineData("fox NOT \"...\"")]
    public void Queries_RankAndHighlightTheSame(string query)
        => Same("", $"SELECT rowid FROM f WHERE f MATCH '{query}'",
            $"SELECT rowid, round(bm25(f), 9), round(bm25(f, 10.0, 0.5), 9), round(rank, 9) FROM f WHERE f MATCH '{query}' ORDER BY rank, rowid",
            $"SELECT highlight(f, 0, '<', '>'), highlight(f, 1, '<', '>'), snippet(f, -1, '<', '>', '...', 3), snippet(f, 1, '<', '>', '...', 8) FROM f WHERE f MATCH '{query}'",
            $"SELECT rowid FROM f WHERE body MATCH '{query.Replace("title :", "", StringComparison.Ordinal).Replace("- ", "", StringComparison.Ordinal)}' ORDER BY rowid DESC");

    [Theory]
    [InlineData("")]
    [InlineData("AND")]
    [InlineData("fox NOT")]
    [InlineData("(fox) run")]
    [InlineData("fox (run)")]
    [InlineData("near(fox run)")]
    [InlineData("NEAR(fox run, x)")]
    [InlineData("NEAR(^fox run)")]
    [InlineData("fox.run")]
    [InlineData("\"fox")]
    [InlineData("missing : fox")]
    [InlineData("fox -run")]
    public void InvalidQueries_GiveTheSameError(string query)
        => Same("", $"SELECT rowid FROM f WHERE f MATCH '{query}'");

    [Fact]
    public void ChangedRows_AreFoundByTheirNewText()
        => Same("", "INSERT INTO f(rowid, title) VALUES (3, 'duplicate')", "INSERT OR IGNORE INTO f(rowid, title) VALUES (3, 'ignored')",
            "INSERT OR REPLACE INTO f(rowid, title) VALUES (3, 'replaced fox')", "UPDATE f SET title = 'slow' WHERE rowid = 1", "SELECT rowid, * FROM f WHERE f MATCH 'fox OR slow'",
            "BEGIN", "DELETE FROM f WHERE rowid > 2", "INSERT INTO f VALUES ('fox again', 'x')", "SELECT rowid FROM f WHERE f MATCH 'fox'", "ROLLBACK",
            "SELECT rowid, rank FROM f", "SELECT rowid, * FROM f", "INSERT INTO f(f) VALUES ('optimize')", "INSERT INTO f(f) VALUES ('rebuild')", "INSERT INTO f(f) VALUES ('nonsense')", "SELECT count(*) FROM f");

    [Fact]
    public void QueriesWithoutAMatch_HaveNoRank()
        => Same("", "SELECT rowid FROM f WHERE f MATCH 'fox'", "SELECT rowid, rank, highlight(f, 0, '[', ']') FROM f ORDER BY rowid");

    [Fact]
    public void TableOptions_AreChecked()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE a USING fts5(x, tokenize = foo)", "CREATE VIRTUAL TABLE a USING fts5(x, foo = 1)", "CREATE VIRTUAL TABLE a USING fts5(rank)",
            "CREATE VIRTUAL TABLE a USING fts5(x other)", "CREATE VIRTUAL TABLE a USING fts5(x, tokenize = 'porter', tokenize = 'ascii')",
            "CREATE VIRTUAL TABLE a USING fts5(x, tokenize = 'unicode61 foo 1')", "CREATE VIRTUAL TABLE a USING fts5(x, y UNINDEXED, tokenize = 'porter')",
            "INSERT INTO a VALUES ('running', 'hidden')", "SELECT * FROM a WHERE a MATCH 'runs'", "SELECT * FROM a WHERE a MATCH 'hidden'");

    [Fact]
    public void Vocabulary_CountsEveryOccurrence()
        => Same("", "CREATE VIRTUAL TABLE v USING fts5vocab(f, 'row')", "SELECT * FROM v ORDER BY term");
}
