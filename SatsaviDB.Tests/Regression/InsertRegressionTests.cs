using SatsaviDB;
using Xunit;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class InsertRegressionTests
{
    [Theory]
    [InlineData(260)]
    [InlineData(300)]
    [InlineData(370)]
    [InlineData(373)]
    [InlineData(374)]
    [InlineData(400)]
    [InlineData(500)]
    public void Insert_RowsAcrossPageSplitBoundaries_ThenCountMatches(int rowCount)
    {
        using var connection = OpenTemporaryFile();
        Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");

        for (int rowId = 0; rowId < rowCount; rowId++)
            Exec(connection, $"INSERT INTO t(id,v) VALUES ({rowId},{rowId})");

        Assert.Equal(rowCount.ToString(), Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Fact]
    public void Insert_374Rows_ThenLimitCanReadFirstPage()
    {
        using var connection = OpenTemporaryFile();
        Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");

        for (int rowId = 0; rowId < 374; rowId++)
            Exec(connection, $"INSERT INTO t(id,v) VALUES ({rowId},{rowId})");

        var rows = Query(connection, "SELECT * FROM t LIMIT 10");
        Assert.Equal(10, rows.Count);
    }
}
