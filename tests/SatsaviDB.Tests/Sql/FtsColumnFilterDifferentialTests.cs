using Xunit;

namespace SatsaviDB.Tests;

public sealed class FtsColumnFilterDifferentialTests
{
    private static readonly string[] Setup =
    {
        "CREATE VIRTUAL TABLE d USING fts5(title, body)",
        "INSERT INTO d VALUES('alpha beta', 'gamma delta')",
        "INSERT INTO d VALUES('gamma', 'alpha')",
        "INSERT INTO d VALUES('other', 'beta alpha')",
    };

    [Theory]
    [InlineData("title:alpha")]
    [InlineData("body:alpha")]
    [InlineData("title : alpha")]
    [InlineData("TITLE:alpha")]
    [InlineData("title:gamma OR body:gamma")]
    [InlineData("title:\"alpha beta\"")]
    [InlineData("body:\"alpha beta\"")]
    [InlineData("{title body}: beta")]
    [InlineData("{title}:gamma")]
    [InlineData("-{title}:gamma")]
    [InlineData("- title : alpha")]
    [InlineData("title:alp*")]
    [InlineData("title:(alpha OR other)")]
    [InlineData("alpha AND body:beta")]
    [InlineData("title:alpha body:gamma")]
    [InlineData("title:alpha NOT body:gamma")]
    [InlineData("alpha")]
    [InlineData("nosuch:alpha")]
    public void ColumnFilter_RestrictsMatchesToTheNamedColumns(string query)
    {
        var script = new System.Collections.Generic.List<string>(Setup)
        {
            $"SELECT rowid FROM d WHERE d MATCH '{query.Replace("'", "''")}' ORDER BY rowid",
        };
        SqliteScriptDifferential.AssertSameTranscript(script.ToArray());
    }
}
