using Xunit;

namespace SatsaviDB.Tests;

public sealed class IntentionalDifferenceTests
{
    [Fact]
    public void ExcludedValues_HaveTheTypeOfTheirColumn()
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE p(id INTEGER PRIMARY KEY, s TEXT, i INTEGER, v)");
        DbHelper.Exec(connection, "INSERT INTO p VALUES (1, 'a', 1, NULL)");
        DbHelper.Exec(connection, "INSERT INTO p VALUES (1, 8, '9', NULL) ON CONFLICT(id) DO UPDATE SET v = typeof(excluded.s) || ' ' || typeof(excluded.i)");

        Assert.Equal("text integer", DbHelper.Scalar(connection, "SELECT v FROM p"));
    }

    [Fact]
    public void FullTextHighlights_IgnoreTheSideThatDidNotMatch()
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE f USING fts5(body)");
        DbHelper.Exec(connection, "INSERT INTO f VALUES ('cat dog and a bird')");

        Assert.Equal("[cat] dog and a bird", DbHelper.Scalar(
            connection, "SELECT highlight(f, 0, '[', ']') FROM f WHERE f MATCH 'cat NOT (fish NOT bird)'"));
    }
}
