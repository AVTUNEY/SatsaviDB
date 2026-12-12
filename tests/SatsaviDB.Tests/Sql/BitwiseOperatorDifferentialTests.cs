using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BitwiseOperatorDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public BitwiseOperatorDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, b)",
            "INSERT INTO t VALUES (1, 2), (2, NULL), (3, 'y'), (4, -8), (5, '12')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT 1 << 3, 5 << 1, 8 >> 1, 1 >> 0, 1 << 63, -8 >> 1")]
    [InlineData("SELECT 1 << -1, 8 >> -1, 8 << 64, -8 >> 70, -8 << 70, 1 << -9223372036854775808, -1 >> 9223372036854775807")]
    [InlineData("SELECT NULL << 1, 1 << NULL, NULL & 1, 1 | NULL, ~NULL, NULL >> NULL")]
    [InlineData("SELECT '3' << '1', 2.9 << 1, 'x' | 1, ~'7'")]
    [InlineData("SELECT id << 2, id >> 1, id & 3, b << 1, 1 << id, b | id, ~b FROM t ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id << 1 > 2 AND 1 << id < 20 ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE b & 4 ORDER BY id")]
    public void BitwiseOperators_MatchSqlite(string sql) => _db.AssertSameRows(sql);
}
