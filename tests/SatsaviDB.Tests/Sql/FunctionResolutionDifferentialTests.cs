using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FunctionResolutionDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public FunctionResolutionDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(a INTEGER, b INTEGER, g INTEGER, s TEXT)",
            "INSERT INTO t VALUES (1, 5, 1, ' x '), (7, 2, 1, 'y'), (3, NULL, 2, NULL)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT max(1, 5), min(3, 2, 9), max('a', 'b'), min(1, NULL), max(NULL, 1), max(2, 2.0), typeof(max(2, 2.0))")]
    [InlineData("SELECT a, b, max(a, b), min(a, b) FROM t ORDER BY a")]
    [InlineData("SELECT max(a), min(b), max(s) FROM t")]
    [InlineData("SELECT g, max(a, b), max(a), min(b) FROM t GROUP BY g ORDER BY g")]
    [InlineData("SELECT g, max(max(a, b)), min(min(a, b, 4)) FROM t GROUP BY g ORDER BY g")]
    [InlineData("SELECT a FROM t WHERE max(a, b) > 4 ORDER BY a")]
    [InlineData("SELECT max(a, b) FROM t UNION SELECT 0 ORDER BY 1")]
    [InlineData("SELECT trim(s), ltrim(s), rtrim(s), trim(s, ' x') FROM t ORDER BY a")]
    [InlineData("SELECT coalesce(NULL, NULL), coalesce(NULL, 5), coalesce(b, a) FROM t ORDER BY a")]
    [InlineData("SELECT round(2.567), round(2.567, 1), substr('abcdef', 2), substr('abcdef', 2, 2)")]
    [InlineData("SELECT concat('a', 'b'), concat_ws('-', 'a', NULL, 'b'), char(65, 66), printf('%d %d', 1)")]
    [InlineData("SELECT date('2020-01-01', '+1 day'), unhex('41'), log(100), instr('abc', 'c')")]
    [InlineData("SELECT count(), count(*), count(a), count(DISTINCT g) FROM t")]
    public void ScalarAndAggregateOverloads_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT nosuchfunc(1)", "no such function: nosuchfunc")]
    [InlineData("SELECT a FROM t WHERE nosuchfunc(a) = 1", "no such function: nosuchfunc")]
    [InlineData("SELECT upper()", "wrong number of arguments to function upper()")]
    [InlineData("SELECT upper('a', 'b')", "wrong number of arguments to function upper()")]
    [InlineData("SELECT abs(1, 2)", "wrong number of arguments to function abs()")]
    [InlineData("SELECT max()", "wrong number of arguments to function max()")]
    [InlineData("SELECT coalesce(1)", "wrong number of arguments to function coalesce()")]
    [InlineData("SELECT substr('a')", "wrong number of arguments to function substr()")]
    [InlineData("SELECT trim()", "wrong number of arguments to function trim()")]
    [InlineData("SELECT round()", "wrong number of arguments to function round()")]
    [InlineData("SELECT count(a, b) FROM t", "wrong number of arguments to function count()")]
    [InlineData("SELECT sum() FROM t", "wrong number of arguments to function sum()")]
    [InlineData("SELECT group_concat() FROM t", "wrong number of arguments to function group_concat()")]
    [InlineData("SELECT random(1)", "wrong number of arguments to function random()")]
    [InlineData("SELECT row_number(1) OVER () FROM t", "wrong number of arguments to function row_number()")]
    [InlineData("SELECT rank() FROM t", "misuse of window function rank()")]
    [InlineData("UPDATE t SET a = nosuchfunc(a)", "no such function: nosuchfunc")]
    public void UnknownFunctionOrWrongArity_FailsAtPrepareLikeSqlite(string sql, string expectedMessage)
    {
        _db.AssertSameError(sql, expectedMessage);
    }
}
