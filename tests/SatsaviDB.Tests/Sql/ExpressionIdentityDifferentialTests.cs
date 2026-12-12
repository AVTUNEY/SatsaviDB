using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ExpressionIdentityDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public ExpressionIdentityDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v, n INTEGER)",
            "INSERT INTO t VALUES (1, 'a', 3), (2, 'A', 2), (3, 'a', 1), (4, 'b', 5), (5, NULL, 4)",
            "CREATE TABLE u(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO u VALUES (1, 'a'), (2, 'A')");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> Queries()
    {
        yield return ["SELECT v = 'a', v = 'A', count(*) FROM t GROUP BY v = 'a', v = 'A'"];
        yield return ["SELECT V = 'a', count(*) FROM t GROUP BY v = 'a'"];
        yield return ["SELECT v = 'a' FROM t GROUP BY v = 'a', v = 'A'"];
        yield return ["SELECT v || 'x', v || 'X' FROM t GROUP BY v || 'x', v || 'X'"];
        yield return ["SELECT n > 2, sum(v = 'a'), sum(v = 'A') FROM t GROUP BY n > 2"];
        yield return ["SELECT n > 2, sum(v = 'a') FROM t GROUP BY n > 2 HAVING sum(v = 'A') > 0"];
        yield return ["SELECT sum(v = 'a') FROM t HAVING sum(v = 'A') > 1"];
        yield return ["SELECT count(CASE WHEN v = 'a' THEN 1 END), count(CASE WHEN v = 'A' THEN 1 END) FROM t"];
        yield return ["SELECT max(v || 'x'), max(v || 'X') FROM t"];
        yield return ["SELECT id, (SELECT count(*) FROM u WHERE u.v = t.v || '' AND t.v = 'a'), (SELECT count(*) FROM u WHERE u.v = t.v || '' AND t.v = 'A') FROM t"];
        yield return ["SELECT id, (SELECT max(t.v || 'x' || u.id) || max(t.v || 'X' || u.id) FROM u) FROM t"];
        yield return ["SELECT id, row_number() OVER (ORDER BY v = 'a', id), row_number() OVER (ORDER BY v = 'A', id) FROM t"];
        yield return ["SELECT id, sum(n) OVER (PARTITION BY v = 'a' ORDER BY id), sum(n) OVER (PARTITION BY v = 'A' ORDER BY id) FROM t"];
        yield return ["SELECT DISTINCT v = 'a', v = 'A' FROM t"];
        yield return ["SELECT CASE WHEN v = 'a' THEN 'x' ELSE 'y' END, count(*) FROM t GROUP BY CASE WHEN v = 'a' THEN 'X' ELSE 'y' END"];
        yield return ["SELECT id FROM t WHERE v || 'X' = 'ax'"];
        yield return ["SELECT id FROM t WHERE v || 'x' = 'ax'"];
        yield return ["SELECT id FROM t WHERE v = 'a' AND v = 'A'"];
        yield return ["SELECT id FROM t WHERE v = 'a' OR v = 'A'"];
        yield return ["SELECT id FROM t WHERE n > 0 AND v IN ('a') AND v IN ('A')"];
        yield return ["SELECT id FROM t WHERE v >= 'A' AND v >= 'a'"];
        yield return ["SELECT id FROM t WHERE v BETWEEN 'A' AND 'A'"];
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void StringLiteralsDifferingOnlyInCaseAreDistinct(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX t_v ON t(v)", "CREATE INDEX t_vx ON t(v || 'x')", "CREATE INDEX t_part ON t(n) WHERE v = 'a'", "ANALYZE");
        _db.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT id, v FROM t ORDER BY v = 'a', v = 'A', id")]
    [InlineData("SELECT v = 'a' FROM t ORDER BY v = 'A', v = 'a'")]
    [InlineData("SELECT v = 'a', count(*) FROM t GROUP BY v = 'a', v = 'A' ORDER BY v = 'A', v = 'a'")]
    [InlineData("SELECT n FROM t WHERE v = 'A' AND n > 0 ORDER BY n")]
    public void OrderingKeepsLiteralsApart(string sql)
    {
        _db.AssertSameRows(sql);
        _db.Exec("CREATE INDEX t_part ON t(n) WHERE v = 'a'", "ANALYZE");
        _db.AssertSameRows(sql);
    }
}
