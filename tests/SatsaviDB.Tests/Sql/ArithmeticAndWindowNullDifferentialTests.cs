using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ArithmeticAndWindowNullDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public ArithmeticAndWindowNullDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE w(id INTEGER PRIMARY KEY, g INTEGER, v)",
            "INSERT INTO w VALUES (1, 1, 30), (2, 1, 10), (3, 2, 20), (4, 3, NULL), (5, 3, NULL), (6, 4, NULL), (7, 4, 2.5), (8, 5, '7')",
            "CREATE TABLE wi(id INTEGER PRIMARY KEY, g INTEGER, v INTEGER, nn INTEGER NOT NULL)",
            "INSERT INTO wi VALUES (1, 1, 30, 1), (2, 1, 10, 2), (3, 2, 20, 3), (4, 3, NULL, 4), (5, 3, NULL, 5), (6, 4, NULL, 6), (7, 4, 2, 7), (8, 5, 7, 8)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT 9223372036854775806 + 3, typeof(9223372036854775806 + 3)")]
    [InlineData("SELECT -9223372036854775807 - 10, 9223372036854775807 * 2, 4611686018427387904 * 2, -4611686018427387904 * 2")]
    [InlineData("SELECT 9223372036854775807 + 0, -9223372036854775808 - 0, 3037000500 * 3037000500")]
    [InlineData("SELECT -9223372036854775808 / -1, typeof(-9223372036854775808 / -1), -9223372036854775808 % -1, 5 % -1")]
    [InlineData("SELECT 5 % 0, 5.0 % 0, 5 / 0, 5.0 / 0, 5.5 % 2, typeof(5.5 % 2), -7 % 3, 7 % -3, 7.9 % 3.9")]
    [InlineData("SELECT 1 + '1', typeof(1 + '1'), 1 + '1.5', '12abc' + 1, typeof('12abc' + 1), 'abc' + 1, typeof('abc' + 1), ' 12 ' + 1")]
    [InlineData("SELECT '1.0' + 1, typeof('1.0' + 1), '1e2' + 1, '0x10' + 1, '-' + 1, '.5' + 1, '5.' + 1, x'3132' + 1")]
    [InlineData("SELECT '1.5x' + 1, typeof('1.5x' + 1), '1e2x' + 1, '.5x' + 1, '.x' + 1, typeof('.x' + 1), '5e' + 1, '+5x' + 1, '  -3z' * 2")]
    [InlineData("SELECT 1 / '1', typeof(1 / '1'), 7 / '2', 7 / '2.0', 7 % '3', '7' * '3', '7' - '3'")]
    [InlineData("SELECT -'5', typeof(-'5'), -'5.5', -'abc', -'12abc', -x'31', -NULL, -(-9223372036854775808), typeof(-(-9223372036854775808))")]
    [InlineData("SELECT CAST(2.5 AS INTEGER), CAST(-2.5 AS INTEGER), CAST('abc' AS INTEGER), CAST('12abc' AS INTEGER), CAST('  7 ' AS INTEGER)")]
    [InlineData("SELECT CAST(2.0 AS NUMERIC), typeof(CAST(2.0 AS NUMERIC)), CAST('5' AS NUMERIC), typeof(CAST('5' AS NUMERIC)), CAST('5.0' AS NUMERIC), typeof(CAST('5.0' AS NUMERIC)), CAST(2.5 AS NUMERIC)")]
    [InlineData("SELECT CAST('abc' AS NUMERIC), typeof(CAST('abc' AS NUMERIC)), CAST('12abc' AS REAL), CAST(5 AS REAL), typeof(CAST(5 AS REAL)), CAST(5 AS TEXT), typeof(CAST(5 AS BLOB))")]
    [InlineData("SELECT CAST(1e300 AS INTEGER), CAST(-1e300 AS INTEGER), CAST('9223372036854775808' AS INTEGER), CAST(9223372036854775807.0 AS INTEGER)")]
    [InlineData("SELECT CAST('5' AS BOOLEAN), typeof(CAST('5' AS BOOLEAN)), CAST(5 AS VARCHAR(10)), typeof(CAST(5 AS VARCHAR(10))), typeof(CAST('5' AS DATETIME)), typeof(CAST('5' AS FLOATING))")]
    [InlineData("SELECT CAST(x'3132' AS INTEGER), CAST('1e3' AS INTEGER), CAST('1e3' AS NUMERIC), typeof(CAST('1e3' AS NUMERIC)), CAST('0x10' AS INTEGER), CAST('1.5x' AS NUMERIC)")]
    [InlineData("SELECT g, v + 1, v * 2, -v, CAST(v AS INTEGER) FROM w ORDER BY id")]
    public void Arithmetic_MatchesSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g), typeof(sum(v) OVER (PARTITION BY g)) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (ORDER BY v, id) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER () FROM w ORDER BY id")]
    [InlineData("SELECT sum(v) OVER (), typeof(sum(v) OVER ()) FROM w WHERE g = 3")]
    [InlineData("SELECT id, total(v) OVER (PARTITION BY g), avg(v) OVER (PARTITION BY g), count(v) OVER (PARTITION BY g) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g) AS s FROM w ORDER BY s, id")]
    [InlineData("SELECT id, SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM wi LIMIT 100")]
    [InlineData("SELECT id, SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM wi LIMIT 3")]
    [InlineData("SELECT id, SUM(v) OVER (ORDER BY id) FROM wi")]
    [InlineData("SELECT id, TOTAL(v) OVER (ORDER BY id) FROM wi")]
    [InlineData("SELECT id, SUM(nn) OVER (ORDER BY id) FROM wi")]
    [InlineData("SELECT id, SUM(v) OVER (ORDER BY id DESC) FROM wi ORDER BY id")]
    public void WindowSumOverNulls_MatchesSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void WindowSumFastPaths_MatchGeneralPath()
    {
        string[] fast =
        {
            "SELECT id, SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM wi LIMIT 100",
            "SELECT id, SUM(nn) OVER (ORDER BY id) FROM wi",
        };
        string[] general =
        {
            "SELECT id, SUM(v + 0) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM wi LIMIT 100",
            "SELECT id, SUM(nn + 0) OVER (ORDER BY id) FROM wi",
        };
        for (int i = 0; i < fast.Length; i++)
            Assert.Equal(_db.QuerySatsavi(general[i]), _db.QuerySatsavi(fast[i]));
    }

    [Theory]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 9223372036854775800 UNION ALL SELECT x + 3 FROM c WHERE x < 9223372036854775807) SELECT x FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 9223372036854775800 UNION ALL SELECT x + 3 FROM c WHERE x < 9223372036854775807) SELECT sum(x) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 10) SELECT max(x), typeof(max(x)), max(x) + 1 FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 10) SELECT max(x) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 2 FROM c WHERE x <= 10) SELECT x FROM c")]
    [InlineData("SELECT max(v), typeof(max(v)), min(v) + 1 FROM wi")]
    public void RecursiveCountersAndWrappedAggregates_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }
}
