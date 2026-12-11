using Xunit;

namespace SatsaviDB.Tests;

public sealed class VirtualTableAndViewDmlDifferentialTests
{
    [Fact]
    public void UpdateOnFtsTable_RewritesTheDocumentAndLeavesTheCatalogAlone()
    {
        using var harness = new SqliteDifferentialHarness();
        SqliteScriptDifferential.AssertSameTranscriptOn(harness,
            "CREATE TABLE z(a)",
            "CREATE VIRTUAL TABLE f USING fts5(title, body)",
            "INSERT INTO f VALUES('t1', 'hello world'), ('t2', 'other thing')",
            "INSERT INTO f(rowid, title, body) VALUES(10, 't10', 'tenth hello')",
            "UPDATE f SET body = 'changed text' WHERE rowid = 1",
            "PRAGMA integrity_check",
            "SELECT rowid, title, body FROM f ORDER BY rowid",
            "SELECT rowid FROM f WHERE f MATCH 'changed' ORDER BY rowid",
            "SELECT rowid FROM f WHERE f MATCH 'hello' ORDER BY rowid",
            "UPDATE f SET title = upper(title)",
            "PRAGMA integrity_check",
            "SELECT rowid, title, body FROM f ORDER BY rowid",
            "DELETE FROM f WHERE rowid = 2",
            "PRAGMA integrity_check",
            "SELECT rowid, title, body FROM f ORDER BY rowid",
            "SELECT rowid FROM f WHERE f MATCH 'thing'",
            "INSERT INTO z VALUES(1)",
            "SELECT a FROM z");

        Assert.Equal(new[] { "z", "f", "f_content" },
            DbHelper.Column(harness.Satsavi, "SELECT name FROM satsavi_master ORDER BY rowid").ToArray());
    }

    [Fact]
    public void UpdateOrDeleteOnViewWithoutTrigger_FailsWithoutTouchingTheCatalog()
    {
        using var harness = new SqliteDifferentialHarness();
        SqliteScriptDifferential.AssertSameTranscriptOn(harness,
            "CREATE TABLE z(a)",
            "INSERT INTO z VALUES(1)",
            "CREATE VIEW v AS SELECT a FROM z",
            "UPDATE v SET a = 5",
            "DELETE FROM v",
            "INSERT INTO v VALUES(2)",
            "SELECT a FROM z",
            "SELECT a FROM v",
            "PRAGMA integrity_check");

        Assert.Equal(new[] { "z", "v" },
            DbHelper.Column(harness.Satsavi, "SELECT name FROM satsavi_master ORDER BY rowid").ToArray());
    }

    [Fact]
    public void DeleteFromFts_RemovesEveryMatchingDocument()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE f USING fts5(b)",
            "INSERT INTO f(b) VALUES('a'), ('b'), ('c'), ('d')",
            "DELETE FROM f WHERE b <> 'a'",
            "SELECT rowid, b FROM f ORDER BY rowid",
            "INSERT INTO f(b) VALUES('x'), ('y'), ('z')",
            "DELETE FROM f",
            "SELECT count(*) FROM f",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void PositionalInsertIntoFts_FillsTheDeclaredColumns()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE d USING fts5(title, body)",
            "INSERT INTO d VALUES('a', 'hello world')",
            "INSERT INTO d(body, title) VALUES('zzz', 'b')",
            "INSERT INTO d VALUES('only one')",
            "SELECT rowid, title, body FROM d ORDER BY rowid",
            "PRAGMA integrity_check");
    }
}
