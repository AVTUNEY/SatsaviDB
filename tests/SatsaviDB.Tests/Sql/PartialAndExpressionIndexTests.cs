using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PartialAndExpressionIndexTests : IDisposable
{
    private static readonly string[] PartialIndexQueries =
    {
        "SELECT a FROM pt ORDER BY a",
        "SELECT a FROM pt ORDER BY a DESC",
        "SELECT a, b FROM pt WHERE a = 1",
        "SELECT a, b FROM pt WHERE a = 3",
        "SELECT a FROM pt WHERE a > 1 ORDER BY a",
        "SELECT a FROM pt WHERE a > 2 ORDER BY a",
        "SELECT a FROM pt WHERE 2 < a ORDER BY a",
        "SELECT a FROM pt WHERE a > 2 AND a < 5 ORDER BY a",
        "SELECT a FROM pt WHERE a IN (1, 3) ORDER BY a",
        "SELECT count(*) FROM pt WHERE a < 3",
        "SELECT count(*) FROM pt WHERE a = 1",
        "SELECT count(*) FROM pt WHERE a > 2",
        "SELECT DISTINCT a FROM pt ORDER BY a",
        "SELECT a, count(*) FROM pt GROUP BY a ORDER BY a",
        "SELECT a, count(*) FROM pt WHERE c > 0 GROUP BY a ORDER BY a",
        "SELECT a, sum(c) FROM pt WHERE a > 2 GROUP BY a ORDER BY a",
        "SELECT b FROM pt ORDER BY b",
        "SELECT b FROM pt WHERE b = 'Q'",
        "SELECT b FROM pt WHERE b = 'Q' AND c > 0",
        "SELECT b FROM pt WHERE b >= 'a' AND c IS NOT NULL ORDER BY b",
        "SELECT c FROM pt WHERE a = 2 ORDER BY c",
        "SELECT max(a), min(a) FROM pt",
    };

    private static readonly string[] ExpressionIndexQueries =
    {
        "SELECT a FROM pt ORDER BY a",
        "SELECT a, b FROM pt WHERE a = 1",
        "SELECT a FROM pt WHERE a > 1 ORDER BY a",
        "SELECT a FROM pt WHERE lower(b) = 'q' ORDER BY a",
        "SELECT a FROM pt WHERE lower(b) > 'm' ORDER BY a",
        "SELECT b FROM pt ORDER BY lower(b), a",
        "SELECT DISTINCT a FROM pt ORDER BY a",
        "SELECT a, count(*) FROM pt GROUP BY a ORDER BY a",
        "SELECT count(*) FROM pt WHERE a = 2",
    };

    private readonly SqliteDifferentialPair _pair = new();

    public PartialAndExpressionIndexTests()
    {
        _pair.Exec(
            "CREATE TABLE pt(a, b, c)",
            "INSERT INTO pt VALUES (1,'z',10),(2,'a',20),(2,'q',30),(3,'m',40),(NULL,'n',50),(5,'Q',NULL)");
    }

    public void Dispose() => _pair.Dispose();

    [Fact]
    public void PartialIndexes_ReturnSameRowsAsSqlite()
    {
        AssertAll(PartialIndexQueries);
        _pair.Exec(
            "CREATE INDEX pt_a_part ON pt(a) WHERE a > 2",
            "CREATE INDEX pt_b_part ON pt(b) WHERE c IS NOT NULL");
        AssertAll(PartialIndexQueries);
        _pair.AssertIntegrityOk();
    }

    [Fact]
    public void ExpressionIndexes_ReturnSameRowsAsSqlite()
    {
        AssertAll(ExpressionIndexQueries);
        _pair.Exec(
            "CREATE INDEX pt_lower_b ON pt(lower(b))",
            "CREATE INDEX pt_lower_b_a ON pt(lower(b), a)");
        AssertAll(ExpressionIndexQueries);
        _pair.AssertIntegrityOk();
    }

    [Fact]
    public void IndexMaintenance_RespectsPartialPredicateAndExpressionValues()
    {
        _pair.Exec(
            "CREATE INDEX pt_a_part ON pt(a) WHERE a > 2",
            "CREATE INDEX pt_b_part ON pt(b) WHERE c IS NOT NULL",
            "CREATE INDEX pt_lower_b ON pt(lower(b))",
            "INSERT INTO pt VALUES (0,'Zz',60),(7,'k',NULL),(NULL,NULL,NULL)",
            "INSERT INTO pt(a, b, c) SELECT a + 100, upper(b), c FROM pt WHERE a < 3",
            "UPDATE pt SET a = 9 WHERE a = 1",
            "UPDATE pt SET a = 0 WHERE a = 3",
            "UPDATE pt SET c = NULL WHERE b = 'a'",
            "UPDATE pt SET b = 'X' WHERE c = 30",
            "UPDATE pt SET c = 70 WHERE b = 'k'",
            "DELETE FROM pt WHERE a = 2 AND c = 20");

        _pair.AssertIntegrityOk();
        AssertAll(PartialIndexQueries);
        AssertAll(ExpressionIndexQueries);
        _pair.AssertSameRows("SELECT a FROM pt WHERE lower(b) = 'x'");
        _pair.AssertSameRows("SELECT a FROM pt WHERE lower(b) = 'q' ORDER BY a");
        _pair.AssertSameRows("SELECT b FROM pt WHERE b = 'X' AND c > 0");
        _pair.AssertSameRows("SELECT b FROM pt WHERE b = 'k' AND c IS NOT NULL");

        _pair.Reopen();
        _pair.AssertIntegrityOk();
        AssertAll(PartialIndexQueries);
        AssertAll(ExpressionIndexQueries);
    }

    [Fact]
    public void InsertSelectAndDefaultValues_MaintainIndexes()
    {
        _pair.Exec(
            "CREATE TABLE src(x)",
            "INSERT INTO src VALUES (1),(2),(3)",
            "CREATE TABLE dst(a, b DEFAULT 7)",
            "CREATE INDEX dst_a ON dst(a)",
            "CREATE INDEX dst_b ON dst(b)",
            "INSERT INTO dst(a) SELECT x FROM src",
            "INSERT INTO dst DEFAULT VALUES");

        _pair.AssertIntegrityOk();
        _pair.AssertSameRows("SELECT a FROM dst WHERE a = 2");
        _pair.AssertSameRows("SELECT count(*) FROM dst WHERE b = 7");
        _pair.AssertSameRows("SELECT rowid FROM dst WHERE a IS NULL");
    }

    [Fact]
    public void PartialUniqueIndex_DoesNotProveSubqueryColumnUnique()
    {
        _pair.Exec(
            "CREATE TABLE po(id INTEGER PRIMARY KEY, k)",
            "INSERT INTO po VALUES (1,1),(2,2),(3,3)",
            "CREATE TABLE pu(k, flag)",
            "INSERT INTO pu VALUES (1,0),(1,0),(2,1),(5,1)",
            "CREATE UNIQUE INDEX pu_k ON pu(k) WHERE flag = 1");

        _pair.AssertSameRows("SELECT id FROM po WHERE k IN (SELECT k FROM pu) ORDER BY id");
        _pair.AssertSameRows("SELECT count(*) FROM po WHERE k IN (SELECT k FROM pu)");
        _pair.AssertSameRows("SELECT id FROM po WHERE EXISTS (SELECT 1 FROM pu WHERE pu.k = po.k) ORDER BY id");
    }

    [Fact]
    public void PartialUniqueIndex_OnlyConstrainsRowsInsidePredicate()
    {
        _pair.Exec(
            "CREATE TABLE pq(a)",
            "CREATE UNIQUE INDEX pq_a ON pq(a) WHERE a > 100",
            "INSERT INTO pq VALUES (1),(1),(101)");

        _pair.AssertSameRows("SELECT a FROM pq ORDER BY a");
        Assert.ThrowsAny<SatsaviException>(() => DbHelper.Exec(_pair.Satsavi, "INSERT INTO pq VALUES (101)"));
        _pair.AssertSameRows("SELECT count(*) FROM pq WHERE a = 1");
    }

    [Fact]
    public void PartialIndexQueries_MatchGeneralPathOnSameData()
    {
        _pair.Exec("CREATE INDEX pt_a_part ON pt(a) WHERE a > 2");
        foreach (string where in new[] { "a = 1", "a = 3", "a > 1", "a > 2", "a < 3", "a IN (1, 3)" })
        {
            var indexed = _pair.QuerySatsavi($"SELECT a, b FROM pt WHERE {where} ORDER BY a, b");
            var general = _pair.QuerySatsavi($"SELECT a, b FROM pt WHERE +({where}) ORDER BY +a, b");
            Assert.True(SqliteDifferentialPair.RowsEqual(general, indexed), where);
        }
    }

    [Fact]
    public void CreateIndex_UnknownColumn_FailsLikeSqlite()
    {
        var error = Assert.ThrowsAny<SatsaviException>(() => DbHelper.Exec(_pair.Satsavi, "CREATE INDEX bad ON pt(zz)"));
        Assert.Contains("no such column: zz", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IndexInfo_ReportsExpressionColumnsLikeSqlite()
    {
        _pair.Exec("CREATE INDEX pt_lower_b ON pt(lower(b))", "CREATE INDEX pt_ab ON pt(a, b)");
        _pair.AssertSameRows("PRAGMA index_info(pt_lower_b)");
        _pair.AssertSameRows("PRAGMA index_info(pt_ab)");
    }

    private void AssertAll(string[] queries)
    {
        foreach (string sql in queries)
            _pair.AssertSameRows(sql);
    }
}
