using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PlannerJoinDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public PlannerJoinDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE a(id INTEGER PRIMARY KEY, x INTEGER)",
            "INSERT INTO a VALUES (1, 10), (2, 20), (3, 30), (4, NULL)",
            "CREATE TABLE b(id INTEGER PRIMARY KEY, aid INTEGER, y INTEGER)",
            "INSERT INTO b VALUES (100, 1, 1), (101, 1, 2), (102, 3, 3), (103, NULL, 4), (104, 9, 5)",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, bid INTEGER, z INTEGER)",
            "INSERT INTO c VALUES (1000, 100, 7), (1001, 102, 8), (1002, 555, 9), (1003, 100, NULL), (1004, NULL, 6)");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> JoinChainQueries() => new[]
    {
        "SELECT a.id, b.id, c.id FROM a JOIN b ON b.aid = a.id JOIN c ON c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a JOIN b ON a.id = b.aid JOIN c ON b.id = c.bid ORDER BY c.z DESC",
        "SELECT a.id, b.id, c.id FROM a JOIN b ON b.aid = a.id JOIN c ON c.bid = b.id AND c.z > a.x / 10",
        "SELECT a.id, b.id, c.id FROM a, b, c WHERE b.aid = a.id AND c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id JOIN c ON c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id ORDER BY a.id, b.id, c.id",
        "SELECT a.id, b.id, c.id FROM a JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id JOIN c ON c.z > 7",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id WHERE c.id IS NULL",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id AND b.y > 1 LEFT JOIN c ON c.bid = b.id WHERE a.x IS NOT NULL",
        "SELECT DISTINCT a.id, c.z FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id",
        "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id LIMIT 3 OFFSET 2",
        "SELECT a.id, count(c.id), count(*), sum(c.z) FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id GROUP BY a.id",
        "SELECT a.x, count(*), sum(c.z) FROM a JOIN b ON b.aid = a.id JOIN c ON c.bid = b.id GROUP BY a.x",
        "SELECT a.id, count(*) FROM a JOIN b ON b.aid = a.id GROUP BY a.id",
        "SELECT a.id, count(b.id) FROM a, b WHERE b.aid = a.id GROUP BY a.id",
        "SELECT a.id, count(b.id) FROM a LEFT JOIN b ON b.aid = a.id WHERE b.y IS NULL OR b.y > 1 GROUP BY a.id",
        "SELECT count(*), count(c.id), count(b.id), sum(c.z) FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id",
        "SELECT count(*) FROM a LEFT JOIN b ON b.aid = a.id JOIN c ON c.z > 7",
        "SELECT count(*) FROM a LEFT JOIN b ON b.aid = a.id WHERE b.y = 2",
        "SELECT sum(c.z) FROM a JOIN b ON b.aid = a.id JOIN c ON c.bid = b.id",
    }.Select(sql => new object[] { sql });

    [Theory]
    [MemberData(nameof(JoinChainQueries))]
    public void JoinChains_MatchSqlite_WithAndWithoutIndexes(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX b_aid ON b(aid)", "CREATE INDEX c_bid ON c(bid)", "ANALYZE");
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX b_aid_y ON b(aid, y)", "CREATE INDEX c_bid_z ON c(bid, z)", "ANALYZE");
        _db.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT b.* FROM a JOIN b ON a.id = b.aid")]
    [InlineData("SELECT b.*, a.x FROM a JOIN b ON a.id = b.aid ORDER BY b.id")]
    [InlineData("SELECT a.*, b.y FROM a JOIN b ON a.id = b.aid")]
    [InlineData("SELECT * FROM a JOIN b ON a.id = b.aid")]
    [InlineData("SELECT * FROM a LEFT JOIN b ON a.id = b.aid")]
    [InlineData("SELECT * FROM a, b WHERE a.id = b.aid")]
    [InlineData("SELECT q.*, p.* FROM a p JOIN b q ON p.id = q.aid")]
    [InlineData("SELECT b.* FROM a LEFT JOIN b ON a.id = b.aid")]
    [InlineData("SELECT b.* FROM a JOIN b ON a.id = b.aid ORDER BY b.y DESC")]
    [InlineData("SELECT DISTINCT b.* FROM a JOIN b ON a.id = b.aid")]
    [InlineData("SELECT a.* FROM a WHERE id IN (SELECT aid FROM b)")]
    [InlineData("SELECT a.*, count(*) FROM a JOIN b ON a.id = b.aid GROUP BY a.id")]
    public void TableStarInJoins_MatchSqlite(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX b_aid ON b(aid)");
        _db.AssertSameRowsUnordered(sql);
    }
}
