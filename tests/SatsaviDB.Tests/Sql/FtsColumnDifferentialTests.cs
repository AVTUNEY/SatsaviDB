using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FtsColumnDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public FtsColumnDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE VIRTUAL TABLE docs USING fts5(title, body)",
            "INSERT INTO docs VALUES ('hello world', 'first body')",
            "INSERT INTO docs(title, body) VALUES ('second', 'another text')",
            "INSERT INTO docs(body, title) VALUES ('third body', 'third')",
            "CREATE TABLE tags(title TEXT, tag TEXT)",
            "INSERT INTO tags VALUES ('second', 's'), ('third', 't')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT title, body FROM docs ORDER BY rowid")]
    [InlineData("SELECT * FROM docs ORDER BY rowid")]
    [InlineData("SELECT rowid, * FROM docs ORDER BY rowid")]
    [InlineData("SELECT docs.* FROM docs ORDER BY rowid")]
    [InlineData("SELECT body, title FROM docs ORDER BY rowid")]
    [InlineData("SELECT title FROM docs WHERE docs MATCH 'body' ORDER BY rowid")]
    [InlineData("SELECT * FROM docs WHERE docs MATCH 'another'")]
    [InlineData("SELECT title, length(body) FROM docs ORDER BY 1")]
    [InlineData("SELECT * FROM docs d JOIN tags t ON d.title = t.title ORDER BY d.rowid")]
    [InlineData("SELECT d.*, t.tag FROM docs d JOIN tags t ON d.title = t.title ORDER BY d.rowid")]
    [InlineData("SELECT * FROM (SELECT * FROM docs) ORDER BY title")]
    public void ColumnReads_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT count(*) FROM docs")]
    [InlineData("SELECT count(*) FROM docs WHERE docs MATCH 'body'")]
    [InlineData("SELECT count(*), count(title) FROM docs")]
    public void Count_MatchesSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void Count_AfterDelete_MatchesSqlite()
    {
        _db.ExecBoth("DELETE FROM docs WHERE rowid = 1");
        _db.AssertSameRows("SELECT count(*) FROM docs");
        _db.AssertSameRows("SELECT * FROM docs ORDER BY rowid");
    }

    [Fact]
    public void InsertWithoutColumnList_RejectsWrongValueCount()
    {
        _db.AssertSameError(
            "INSERT INTO docs VALUES (1, 'x', 'y')",
            "table docs has 2 columns but 3 values were supplied");
    }

    [Fact]
    public void ColumnReads_SurviveReopen()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "fts.satsavi");
        try
        {
            using (SatsaviConnection first = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(first, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
                DbHelper.Exec(first, "INSERT INTO docs VALUES ('hello world', 'first body')");
                DbHelper.Exec(first, "INSERT INTO docs(body, title) VALUES ('third body', 'third')");
            }

            using SatsaviConnection reopened = DbHelper.OpenFile(path);
            Assert.Equal(
                new[] { new[] { "hello world", "first body" }, new[] { "third", "third body" } },
                DbHelper.Query(reopened, "SELECT * FROM docs ORDER BY rowid"));
            Assert.Equal(new[] { new[] { "2" } }, DbHelper.Query(reopened, "SELECT count(*) FROM docs"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
