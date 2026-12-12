using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WindowFrameSpecificationDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public WindowFrameSpecificationDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, p, a, v, s TEXT COLLATE NOCASE)",
            "INSERT INTO t VALUES (1,1,1,10,'a'),(2,1,1,20,'A'),(3,1,2,30,'b'),(4,1,3,40,'B'),(5,2,NULL,50,'c'),(6,2,NULL,60,'C')," +
            "(7,2,5,NULL,NULL),(8,2,7,80,'a'),(9,2,7,90.5,'b'),(10,3,'x',100,NULL)",
            "CREATE TABLE u(k INTEGER PRIMARY KEY, z)",
            "INSERT INTO u VALUES (1, 'p'), (3, 'q'), (9, 'r'), (20, 's')");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> Frames()
    {
        string[] frames =
        [
            "ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING",
            "ROWS BETWEEN 1 PRECEDING AND 2 PRECEDING",
            "ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING",
            "ROWS BETWEEN 2 FOLLOWING AND 1 FOLLOWING",
            "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING",
            "ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING",
            "ROWS 1000000000000 PRECEDING",
            "GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW",
            "GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING",
            "GROUPS BETWEEN 2 PRECEDING AND 1 PRECEDING",
            "GROUPS BETWEEN 1 PRECEDING AND 2 PRECEDING",
            "GROUPS BETWEEN 1 FOLLOWING AND 2 FOLLOWING",
            "GROUPS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING",
            "GROUPS BETWEEN UNBOUNDED PRECEDING AND 1 FOLLOWING",
            "GROUPS BETWEEN 9223372036854775807 PRECEDING AND 9223372036854775807 FOLLOWING",
            "RANGE BETWEEN 2 PRECEDING AND 1 FOLLOWING",
            "RANGE BETWEEN 1 PRECEDING AND 2 PRECEDING",
            "RANGE BETWEEN 1 FOLLOWING AND 2.5 FOLLOWING",
            "RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING",
            "RANGE UNBOUNDED PRECEDING",
        ];
        string[] exclusions = ["", " EXCLUDE NO OTHERS", " EXCLUDE CURRENT ROW", " EXCLUDE GROUP", " EXCLUDE TIES"];
        foreach (string frame in frames)
        {
            foreach (string exclusion in exclusions)
                yield return [frame + exclusion];
        }
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public void EveryFrame_MatchesSqlite(string frame)
    {
        foreach (string order in new[] { "a", "a DESC", "a NULLS LAST", "a DESC NULLS FIRST", "s", "s COLLATE BINARY DESC" })
        {
            foreach (string partition in new[] { "", "PARTITION BY p " })
            {
                string window = $"({partition}ORDER BY {order} {frame})";
                if (!frame.StartsWith("ROWS", StringComparison.Ordinal))
                    _db.AssertSameRows($"SELECT id, count(*) OVER {window}, count(v) OVER {window}, max(v) OVER {window} FROM t ORDER BY id");
                if (frame.StartsWith("RANGE", StringComparison.Ordinal))
                    continue;

                window = $"({partition}ORDER BY {order}, id {frame})";
                _db.AssertSameRows($"SELECT id, sum(v) OVER {window}, total(v) OVER {window}, avg(v) OVER {window}, min(v) OVER {window} FROM t ORDER BY id");
                _db.AssertSameRows($"SELECT id, group_concat(v) OVER {window}, json_group_array(id) OVER {window} FROM t ORDER BY id");
                _db.AssertSameRows($"SELECT id, first_value(v) OVER {window}, last_value(v) OVER {window}, nth_value(v, 2) OVER {window} FROM t ORDER BY id");
                _db.AssertSameRows($"SELECT id, count(*) FILTER (WHERE v > 30) OVER {window}, sum(v) FILTER (WHERE id % 2) OVER {window} FROM t ORDER BY id");
            }
        }
    }

    [Theory]
    [InlineData("SELECT id, count(*) OVER (GROUPS CURRENT ROW), count(*) OVER (ROWS 1 PRECEDING), count(*) OVER (GROUPS 1 PRECEDING EXCLUDE GROUP) FROM t ORDER BY id")]
    [InlineData("SELECT id, count(*) OVER (PARTITION BY s), rank() OVER (ORDER BY s), dense_rank() OVER (PARTITION BY p ORDER BY s DESC) FROM t ORDER BY id")]
    [InlineData("SELECT id, group_concat(v) OVER (ORDER BY a, id), group_concat(v, '-') OVER (PARTITION BY p ORDER BY id) FROM t ORDER BY id")]
    [InlineData("SELECT id, string_agg(v, '+') OVER (ORDER BY id ROWS 1 PRECEDING), json_group_object(id, v) OVER (PARTITION BY p ORDER BY id) FROM t ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (ORDER BY id ROWS 1 + 1 PRECEDING), sum(v) OVER (ORDER BY id ROWS '1' PRECEDING) FROM t ORDER BY id")]
    [InlineData("SELECT id, lag(id, a) OVER (ORDER BY id), lead(v, 1, a) OVER (ORDER BY id), lag(a, NULL, 'd') OVER (ORDER BY id), lag(id, -1) OVER (ORDER BY id) FROM t ORDER BY id")]
    [InlineData("SELECT id, ntile(3) OVER (PARTITION BY p ORDER BY id), percent_rank() OVER (ORDER BY a), cume_dist() OVER (PARTITION BY p ORDER BY a) FROM t ORDER BY id")]
    [InlineData("SELECT id, max(s) OVER (ORDER BY id), min(s) OVER (ORDER BY id ROWS 1 PRECEDING) FROM t ORDER BY id")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id) FROM t WHERE 0")]
    [InlineData("SELECT row_number() OVER (), sum(5) OVER ()")]
    public void WindowFunctions_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT id, sum(v) OVER w FROM t WINDOW w AS (PARTITION BY p ORDER BY id ROWS 1 PRECEDING EXCLUDE CURRENT ROW) ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (w ROWS 1 PRECEDING) FROM t WINDOW w AS (PARTITION BY p ORDER BY id) ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (w ORDER BY id) FROM t WINDOW w AS (PARTITION BY p) ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER b FROM t WINDOW a AS (PARTITION BY p), b AS (a ORDER BY id DESC GROUPS 1 PRECEDING) ORDER BY id")]
    public void NamedWindows_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT p, count(*), sum(count(*)) OVER (ORDER BY p) FROM t GROUP BY p ORDER BY p")]
    [InlineData("SELECT p, sum(v) AS s, rank() OVER (ORDER BY sum(v) DESC) AS r FROM t GROUP BY 1 HAVING count(*) > 1 ORDER BY r")]
    [InlineData("SELECT count(*), row_number() OVER () FROM t")]
    [InlineData("SELECT t.id, u.z, row_number() OVER (ORDER BY t.id) FROM t LEFT JOIN u ON u.k = t.id ORDER BY 1")]
    [InlineData("SELECT t.id, u.k, count(*) OVER () FROM t RIGHT JOIN u ON u.k = t.id ORDER BY 2")]
    [InlineData("SELECT t.id, u.k, count(*) OVER (PARTITION BY u.z) FROM t FULL JOIN u ON u.k = t.id ORDER BY 1, 2")]
    [InlineData("SELECT id, (SELECT max(k) FROM u WHERE k <= t.id) + row_number() OVER (ORDER BY id DESC) FROM t ORDER BY id")]
    [InlineData("SELECT id, CASE row_number() OVER (ORDER BY id) WHEN 2 THEN 'two' ELSE a END FROM t ORDER BY id")]
    [InlineData("SELECT * FROM (SELECT id, v, row_number() OVER (PARTITION BY p ORDER BY v DESC, id) AS rn FROM t) WHERE rn = 1 ORDER BY id")]
    public void WindowsOverAggregatesJoinsAndSubqueries_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS -1 PRECEDING) FROM t", "frame starting offset must be a non-negative integer")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS 1.5 PRECEDING) FROM t", "frame starting offset must be a non-negative integer")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id GROUPS BETWEEN 1 PRECEDING AND NULL FOLLOWING) FROM t", "frame ending offset must be a non-negative integer")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS a PRECEDING) FROM t", "frame starting offset must be a non-negative integer")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id RANGE 'a' PRECEDING) FROM t", "frame starting offset must be a non-negative number")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id, v RANGE 1 PRECEDING) FROM t", "RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression")]
    [InlineData("SELECT sum(v) OVER (RANGE 1 PRECEDING) FROM t", "RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression")]
    [InlineData("SELECT ntile(0) OVER (ORDER BY id) FROM t", "argument of ntile must be a positive integer")]
    [InlineData("SELECT nth_value(v, 0) OVER (ORDER BY id) FROM t", "second argument to nth_value must be a positive integer")]
    [InlineData("SELECT sum(v) OVER nope FROM t", "no such window: nope")]
    [InlineData("SELECT sum(v) OVER (w PARTITION BY p) FROM t WINDOW w AS (ORDER BY id)", "cannot override PARTITION clause of window: w")]
    [InlineData("SELECT sum(v) OVER (w ORDER BY v) FROM t WINDOW w AS (ORDER BY id)", "cannot override ORDER BY clause of window: w")]
    [InlineData("SELECT sum(v) OVER (w) FROM t WINDOW w AS (ORDER BY id ROWS 1 PRECEDING)", "cannot override frame specification of window: w")]
    [InlineData("SELECT upper(v) OVER () FROM t", "upper() may not be used as a window function")]
    [InlineData("SELECT row_number() FILTER (WHERE id) OVER () FROM t", "FILTER clause may only be used with aggregate window functions")]
    public void InvalidWindows_FailLikeSqlite(string sql, string message) => _db.AssertSameError(sql, message);

    [Theory]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS 1 FOLLOWING) FROM t", "unsupported frame specification")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS BETWEEN CURRENT ROW AND 1 PRECEDING) FROM t", "unsupported frame specification")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS UNBOUNDED FOLLOWING) FROM t", "near \"FOLLOWING\": syntax error")]
    [InlineData("SELECT sum(v) OVER (ORDER BY id ROWS 1 PRECEDING EXCLUDE ROWS) FROM t", "near \"ROWS\": syntax error")]
    public void InvalidFrameSyntax_FailsLikeSqlite(string sql, string message)
    {
        Assert.Contains(message, _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.EndsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rank() OVER (ORDER BY c), dense_rank() OVER (ORDER BY c)")]
    [InlineData("rank() OVER (ORDER BY c NULLS LAST), dense_rank() OVER (ORDER BY c NULLS LAST)")]
    [InlineData("count(*) OVER (ORDER BY c GROUPS UNBOUNDED PRECEDING)")]
    [InlineData("count(*) OVER (ORDER BY c, id ROWS UNBOUNDED PRECEDING)")]
    [InlineData("count(c) OVER (ORDER BY c, id ROWS UNBOUNDED PRECEDING)")]
    [InlineData("count(c) OVER (ORDER BY c GROUPS UNBOUNDED PRECEDING)")]
    [InlineData("count(*) FILTER (WHERE c > 1) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING)")]
    [InlineData("count(*) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING EXCLUDE CURRENT ROW)")]
    [InlineData("sum(r) OVER (ORDER BY id GROUPS UNBOUNDED PRECEDING)")]
    [InlineData("sum(r) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING EXCLUDE TIES)")]
    [InlineData("sum(r) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING)")]
    [InlineData("sum(r) OVER (ORDER BY id GROUPS BETWEEN 2 PRECEDING AND 1 FOLLOWING)")]
    [InlineData("sum(r) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING EXCLUDE GROUP)")]
    [InlineData("row_number() OVER (PARTITION BY p ORDER BY c, id)")]
    [InlineData("row_number() OVER (PARTITION BY p ORDER BY c NULLS LAST, id)")]
    [InlineData("r - lag(r) OVER (ORDER BY id), lead(r) OVER (ORDER BY id) - r")]
    public void StreamingAndGeneralPaths_Agree(string windows)
    {
        _db.ExecBoth(
            "CREATE TABLE f(id INTEGER PRIMARY KEY, p INTEGER, c INTEGER, r INTEGER NOT NULL)",
            "INSERT INTO f VALUES (1,1,NULL,5),(2,1,NULL,6),(3,2,2,7),(5,2,1,8),(8,1,1,9),(9,1,2,10),(12,2,3,11)",
            "CREATE INDEX f_c ON f(c)",
            "CREATE INDEX f_pc ON f(p, c, id)");
        _db.AssertSameRows($"SELECT * FROM (SELECT id, {windows} FROM f) ORDER BY 1");
        _db.AssertSameRows($"SELECT * FROM (SELECT id, {windows} FROM f WHERE 1) ORDER BY 1");
        Assert.Equal(
            DbHelper.Query(_db.Satsavi, $"SELECT * FROM (SELECT id, {windows} FROM f) ORDER BY 1"),
            DbHelper.Query(_db.Satsavi, $"SELECT * FROM (SELECT id, {windows} FROM f WHERE 1) ORDER BY 1"));
    }

    [Fact]
    public void Frames_SurviveViewsAndTriggers()
    {
        _db.ExecBoth(
            "CREATE VIEW gv AS SELECT id, sum(v) OVER (PARTITION BY p ORDER BY a NULLS LAST GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE TIES) AS s, " +
            "group_concat(id) FILTER (WHERE v > 20) OVER w AS g FROM t WINDOW w AS (ORDER BY id ROWS 2 PRECEDING EXCLUDE CURRENT ROW)",
            "CREATE TABLE log(n INTEGER PRIMARY KEY, x, y)",
            "CREATE TRIGGER tr AFTER INSERT ON u BEGIN " +
            "INSERT INTO log(x, y) SELECT id, count(*) OVER (ORDER BY a DESC NULLS FIRST GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE GROUP) " +
            "FROM t WHERE id <> new.k ORDER BY id; END",
            "INSERT INTO u VALUES (4, 'new')");
        _db.AssertSameRows("SELECT * FROM gv ORDER BY id");
        _db.AssertSameRows("SELECT g FROM gv WHERE s > 50 ORDER BY id");
        _db.AssertSameRows("SELECT * FROM log ORDER BY n");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomFrames_MatchSqlite(int seed)
    {
        var random = new Random(seed);
        string Pick(params string[] choices) => choices[random.Next(choices.Length)];

        _db.ExecBoth("CREATE TABLE w(id INTEGER PRIMARY KEY, p, k, v)");
        for (int id = 1; id <= 25; id++)
            _db.ExecBoth($"INSERT INTO w VALUES ({id}, {Pick("1", "2", "NULL")}, {Pick("NULL", "0", "1", "2", "2.5", "-1", "'x'")}, {Pick("NULL", "1", "2", "0.1", "-3", "10")})");

        for (int i = 0; i < 150; i++)
        {
            string unit = Pick("ROWS", "RANGE", "GROUPS");
            string start = Pick("UNBOUNDED PRECEDING", "CURRENT ROW", "1 PRECEDING", "3 PRECEDING", "1 FOLLOWING", "0 FOLLOWING");
            string end = start.EndsWith("FOLLOWING", StringComparison.Ordinal)
                ? Pick("1 FOLLOWING", "2 FOLLOWING", "UNBOUNDED FOLLOWING")
                : start == "CURRENT ROW"
                    ? Pick("CURRENT ROW", "2 FOLLOWING", "UNBOUNDED FOLLOWING")
                    : Pick("CURRENT ROW", "1 PRECEDING", "2 PRECEDING", "2 FOLLOWING", "UNBOUNDED FOLLOWING");
            string exclude = Pick("", "", "EXCLUDE CURRENT ROW", "EXCLUDE GROUP", "EXCLUDE TIES");
            string order = "k " + Pick("", "DESC", "NULLS LAST", "DESC NULLS FIRST") + (unit == "ROWS" ? ", id" : "");
            string window = $"({Pick("", "PARTITION BY p")} ORDER BY {order} {unit} BETWEEN {start} AND {end} {exclude})";
            _db.AssertSameRows($"SELECT id, {Pick("count(*)", "count(v)", "min(v)", "max(v)")} OVER {window}, count(k) FILTER (WHERE v > 0) OVER {window} FROM w ORDER BY id");
        }
    }
}
