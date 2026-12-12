using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CommonTableSeedDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public CommonTableSeedDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b)",
            "INSERT INTO t VALUES (1, NULL, 2), (2, 3, NULL), (3, 'x', 'y')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("WITH c(x, y, z) AS (SELECT * FROM t) SELECT x, y FROM c ORDER BY x")]
    [InlineData("WITH c(x, y, z) AS (SELECT t.* FROM t) SELECT x, y FROM c ORDER BY x")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT 10 UNION ALL SELECT x + 1 FROM c WHERE x < 3) SELECT * FROM c ORDER BY x")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT id FROM (SELECT id FROM t) UNION ALL SELECT x + 10 FROM c WHERE x < 3) SELECT * FROM c ORDER BY x")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT max(id) FROM t UNION ALL SELECT x + 1 FROM c WHERE x < 6) SELECT * FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT DISTINCT 1 FROM t UNION ALL SELECT x + 1 FROM c WHERE x < 6) SELECT * FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT id FROM t ORDER BY id) SELECT * FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 WHERE 0 UNION ALL SELECT x + 1 FROM c WHERE x < 3) SELECT * FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 6), d(y) AS (SELECT x FROM c WHERE x > 3 UNION ALL SELECT y + 10 FROM d WHERE y < 20) SELECT * FROM d ORDER BY y")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 6), d(y) AS (SELECT 1 UNION ALL SELECT y + 10 FROM d WHERE y < 20) SELECT * FROM d ORDER BY y")]
    [InlineData("WITH s(q) AS (VALUES (4), (5)), c(x) AS (SELECT q FROM s UNION ALL SELECT x + 10 FROM c WHERE x < 13) SELECT * FROM c ORDER BY x")]
    [InlineData("WITH RECURSIVE c(x, y) AS (VALUES (1, 2), (3, 4) UNION ALL SELECT x + 1, y FROM c WHERE x < 4) SELECT * FROM c ORDER BY x, y")]
    [InlineData("WITH RECURSIVE c(x) AS (VALUES (1), (2) UNION ALL SELECT x + 1 FROM c LIMIT 5) SELECT * FROM c")]
    public void CommonTables_MatchSqlite(string sql) => _db.AssertSameRows(sql);
}
