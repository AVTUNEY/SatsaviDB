using Xunit;

namespace SatsaviDB.Tests;

public sealed class BTreeDividerSeekTests
{
    private const string Rows =
        "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300) ";

    [Fact]
    public void UpsertThatGrowsRows_KeepsTheTableBTreeOrdered()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, c)",
            Rows + "INSERT INTO t SELECT i, 'c' || i FROM n",
            Rows + "INSERT INTO t SELECT i, 'y' FROM n WHERE true ON CONFLICT(a) DO UPDATE SET c = c || hex(zeroblob(200))",
            "SELECT count(*), count(DISTINCT rowid), sum(length(c)) FROM t",
            "SELECT a FROM t WHERE a IN (1, 150, 300)",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void ReplaceThatGrowsRows_KeepsTheTableAndIndexesConsistent()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b, c)",
            "CREATE INDEX tb ON t(b)",
            Rows + "INSERT INTO t SELECT i, 'b' || i, 'c' || i FROM n",
            Rows + "INSERT OR REPLACE INTO t SELECT i, 'b' || i, 'y' || hex(zeroblob(200)) FROM n",
            "SELECT count(*), count(DISTINCT rowid) FROM t",
            "SELECT count(*) FROM t WHERE b >= 'b' AND b < 'c'",
            "SELECT a FROM t WHERE b = 'b17'",
            "PRAGMA integrity_check");
    }
}
