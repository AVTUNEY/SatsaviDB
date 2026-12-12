using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ScalarFunctionDifferentialTests : IDisposable
{
    private static readonly string[] Values =
    {
        "NULL", "0", "1", "-1", "9223372036854775807", "-9223372036854775808", "2.5", "-2.5", "0.0", "-0.0",
        "1e308", "1.5e-7", "100.0", "123456789012.0", "'abc'", "'12'", "' 3.5 '", "'-7x'", "''", "'ÄbÇ'", "'äbç'",
        "x'00ff41'", "x''",
    };

    private static readonly string[] SecondValues =
    {
        "NULL", "0", "1", "-1", "2", "2.5", "'a'", "'%s'", "9223372036854775807", "-9223372036854775808", "'1'",
    };

    private readonly SqliteDifferentialHarness _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("abs")]
    [InlineData("round")]
    [InlineData("sign")]
    [InlineData("ceil")]
    [InlineData("ceiling")]
    [InlineData("floor")]
    [InlineData("trunc")]
    [InlineData("sqrt")]
    [InlineData("exp")]
    [InlineData("ln")]
    [InlineData("log")]
    [InlineData("log10")]
    [InlineData("log2")]
    [InlineData("sin")]
    [InlineData("cos")]
    [InlineData("tan")]
    [InlineData("asin")]
    [InlineData("acos")]
    [InlineData("atan")]
    [InlineData("sinh")]
    [InlineData("cosh")]
    [InlineData("tanh")]
    [InlineData("asinh")]
    [InlineData("acosh")]
    [InlineData("atanh")]
    [InlineData("degrees")]
    [InlineData("radians")]
    [InlineData("quote")]
    [InlineData("hex")]
    [InlineData("unhex")]
    [InlineData("char")]
    [InlineData("unicode")]
    [InlineData("length")]
    [InlineData("octet_length")]
    [InlineData("lower")]
    [InlineData("upper")]
    [InlineData("ltrim")]
    [InlineData("rtrim")]
    [InlineData("trim")]
    [InlineData("typeof")]
    [InlineData("concat")]
    [InlineData("unistr_quote")]
    [InlineData("likely")]
    [InlineData("unlikely")]
    public void UnaryFunction_MatchesSqlite(string function)
    {
        var sql = new List<string>();
        foreach (string value in Values)
            sql.Add($"SELECT {function}({value}), typeof({function}({value}))");
        AssertAllMatch(sql);
    }

    [Theory]
    [InlineData("round")]
    [InlineData("instr")]
    [InlineData("substr")]
    [InlineData("ltrim")]
    [InlineData("rtrim")]
    [InlineData("trim")]
    [InlineData("nullif")]
    [InlineData("ifnull")]
    [InlineData("coalesce")]
    [InlineData("max")]
    [InlineData("min")]
    [InlineData("atan2")]
    [InlineData("pow")]
    [InlineData("power")]
    [InlineData("mod")]
    [InlineData("log")]
    [InlineData("concat")]
    [InlineData("concat_ws")]
    [InlineData("char")]
    [InlineData("unhex")]
    [InlineData("like")]
    [InlineData("glob")]
    public void BinaryFunction_MatchesSqlite(string function)
    {
        var sql = new List<string>();
        foreach (string first in Values)
        {
            foreach (string second in SecondValues)
                sql.Add($"SELECT {function}({first}, {second}), typeof({function}({first}, {second}))");
        }
        AssertAllMatch(sql);
    }

    [Fact]
    public void SubstrReplaceAndIif_MatchSqlite()
    {
        var sql = new List<string>();
        foreach (string value in Values)
        {
            sql.Add($"SELECT substr({value}, 2, 1), substr({value}, -2, 5), substr({value}, 0, 2), substr({value}, 3, -2)");
            sql.Add($"SELECT replace({value}, 'b', 'X'), typeof(replace({value}, '', 'X')), replace('abc', {value}, 'X')");
            sql.Add($"SELECT iif({value}, 'y', 'n'), ({value}) || ''");
        }
        sql.Add("SELECT substr('abcdef', 4294967298), substr('abcdef', 2, 4294967298), substr('a🙂b', 2, 1)");
        sql.Add("SELECT hex(char(65, 1114112, -1, 55296, 66)), hex(unhex('41 42', ' ')), unhex('4142', NULL)");
        AssertAllMatch(sql);
    }

    [Fact]
    public void Printf_MatchesSqlite()
    {
        var sql = new List<string>();
        foreach (string value in Values)
        {
            if (value.StartsWith("x'", StringComparison.Ordinal))
                continue;
            sql.Add($"SELECT printf('%d|%s|%f|%g|%e|%x|%c|%q|%Q|%5.2f|%-5d|%05d|%.3s|%w', {value}, {value}, {value}, " +
                $"{value}, {value}, {value}, {value}, {value}, {value}, {value}, {value}, {value}, {value}, {value})");
            sql.Add($"SELECT printf('%!.15g|%!.20e|%#x|%,d|%+.3e|%10.4G|%-8s|%r', {value}, {value}, {value}, {value}, " +
                $"{value}, {value}, {value}, {value})");
        }
        sql.Add("SELECT printf(''), printf('%s', ''), printf('a%yb'), printf('%n', 1), printf('%*d|%-*d|%.*f', 5, 42, 4, 7, 2, 3.14159)");
        sql.Add("SELECT printf('%.0f|%.0f|%.1f|%.2f', 0.5, 1.5, 0.05, 0.005), printf('%!.3s|%.3s', 'ÄbÇd', 'ÄbÇd')");
        sql.Add("SELECT printf(x'00ff41', 1), format('%5r|%r|%r', 1, 12, 113)");
        AssertAllMatch(sql);
    }

    [Fact]
    public void RealToText_MatchesSqlite()
    {
        var sql = new List<string>();
        foreach (string value in new[] { "2.0", "-0.0", "0.1", "1.0/3", "1e15", "1e16", "1e-5", "1e300*1e10", "-1e300*1e10", "123456789012345.0", "0.1+0.2" })
            sql.Add($"SELECT CAST({value} AS TEXT), quote({value}), ({value}) || '', length({value}), printf('%s', {value})");
        sql.Add("SELECT CAST(NULL AS TEXT), CAST(NULL AS INTEGER), CAST(NULL AS REAL)");
        sql.Add("SELECT unistr_quote('a' || char(10) || 'b\\c'''), unistr_quote('a\\b'), unistr_quote(char(127))");
        AssertAllMatch(sql);
    }

    [Fact]
    public void LikeAndGlobCalls_MatchTheOperators()
    {
        _db.ExecBoth(
            "CREATE TABLE p(x)", "INSERT INTO p VALUES('apple'), ('banana'), (NULL), ('A%b')",
            "CREATE TABLE bt(s TEXT)", "INSERT INTO bt VALUES(x'4142'), ('AB')");
        var sql = new List<string>
        {
            "SELECT like('a%', 'abc'), like('A%', 'abc'), like('a\\%', 'a%', '\\'), glob('a*', 'abc'), glob('A*', 'abc')",
            "SELECT like('a%', NULL), like(NULL, 'a'), glob(NULL, 'a'), like('a', 'a', NULL), like('a', 'a', 5)",
            "SELECT LIKE('a%', 'ABC'), Glob('*', ''), like('_b_', 'abc'), glob('[a-c]*', 'b'), like('é%', 'éa', 'é')",
            "SELECT x, like('%an%', x), x LIKE '%an%', glob('*p*', x), x GLOB '*p*', like('A^%%', x, '^') FROM p ORDER BY x",
            "SELECT count(*) FROM p WHERE like('b%', x)",
            "SELECT like('a', 'a', 'xy')",
            "SELECT 'a' LIKE 'a' ESCAPE 'xy'",
            "SELECT like(NULL, 'a', 'xy')",
            "SELECT like('a', 'a', '')",
            "SELECT like('a')",
            "SELECT glob('a', 'b', 'c')",
            "SELECT regexp('a', 'b')",
            "SELECT like(x'41', 'A'), x'41' LIKE x'41', like(x'41', NULL), glob(x'2a', 'x'), NULL LIKE x'41'",
            "SELECT typeof(s), s LIKE 'A%', s GLOB 'A*', s NOT LIKE 'A%' FROM bt ORDER BY typeof(s)",
        };
        AssertAllMatch(sql);
    }

    [Fact]
    public void LikelihoodRequiresAConstantProbability()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "SELECT likelihood(1, 0.5), likelihood('x', 0.0), likelihood(2, 1.0), likelihood(NULL, 1e0), likelihood(3, .25)",
            "SELECT likelihood(1, (0.5))",
            "SELECT likelihood(1, 0)",
            "SELECT likelihood(1, 1)",
            "SELECT likelihood(1, 2.0)",
            "SELECT likelihood(1, -0.1)",
            "SELECT likelihood(1, -0.0)",
            "SELECT likelihood(1, 'abc')",
            "SELECT likelihood(1, NULL)",
            "SELECT likelihood(1, ?1)",
            "SELECT likelihood(1, 0.5 + 0.1)",
            "SELECT LIKELIHOOD(1, 2.0)",
            "CREATE TABLE t(a)",
            "INSERT INTO t VALUES(likelihood(1, 5.0))",
            "INSERT INTO t VALUES(1), (2)",
            "UPDATE t SET a = likelihood(a, 2.0)",
            "DELETE FROM t WHERE likelihood(a, 3.0)",
            "SELECT a FROM t WHERE likelihood(a = 1, 0.9)",
            "SELECT a FROM t WHERE likelihood(a = 1, a)",
            "SELECT (SELECT likelihood(1, 7.0))");
    }

    [Fact]
    public void JsonPaths_FollowSqliteGrammar()
    {
        var sql = new List<string>
        {
            "SELECT json_extract('{\"a\":1}', '$.a'), json_extract('{\"a\":{\"b\":2}}', '$.a.b'), json_extract('{\"a\":{\"b\":2}}', '$.a.c')",
            "SELECT json_extract('{\"a.b\":3}', '$.\"a.b\"'), json_extract('{\"a b\":1}', '$.\"a b\"'), json_extract('{\"a\":1}', '$.a\"')",
            "SELECT json_extract('[1,2,3]', '$[#-1]'), json_extract('[1,2,3]', '$[#]'), json_extract('[1,2,3]', '$[1]'), json_extract('[1,2,3]', '$[#-5]')",
            "SELECT json_extract('[1,2,3]', '$'), json_extract('[[1,[2,9]]]', '$[0][1][#-1]'), json_extract('[1]', '$[99999999999]')",
            "SELECT json_extract(NULL, 'bad'), json_extract('{\"a\":1}', NULL), json_extract('{\"a\":1}', '$.a', NULL)",
            "SELECT json_extract('{\"a\":1,\"b\":[2]}', '$.a', '$.b', '$.c')",
            "SELECT json_extract('{\"a\":1}', '$a')",
            "SELECT json_extract('{\"a\":1}', 'a')",
            "SELECT json_extract('{\"a\":1}', '$.')",
            "SELECT json_extract('{\"a\":1}', '$..a')",
            "SELECT json_extract('{\"a\":1}', '$.a.')",
            "SELECT json_extract('{\"a\":1}', '$.\"a')",
            "SELECT json_extract('{\"a\":[1,2]}', '$.a[')",
            "SELECT json_extract('{\"a\":[1,2]}', '$.a[x]')",
            "SELECT json_extract('[1,2,3]', '$[ 1]')",
            "SELECT json_extract('[1,2,3]', '$[1')",
            "SELECT json_extract('[1,2,3]', '$[-1]')",
            "SELECT json_extract('[1,2,3]', '$[#-]')",
            "SELECT json_extract('{\"a\":1}', '')",
            "SELECT json_extract('{\"a\":1}', 5)",
            "SELECT json_extract('{\"a\":1}', '$ ')",
            "SELECT json_extract('{\"a\":1}', '$.a', 'bad')",
            "SELECT json_type('{\"a\":1}', '$.a'), json_type('{\"a\":1}', 'bad')",
            "SELECT json_type('[1,2.5]', '$[#-1]'), json_type('{\"a\":1}', NULL)",
            "SELECT '{\"a\":1}' ->> 'a', '{\"a\":1}' ->> '$.a', '[5,6]' ->> 1, '[5,6]' ->> -1, '{\"a\":[1]}' -> 'a', '{\"a\":1}' -> '$.a'",
            "SELECT '{\"a b\":7}' ->> 'a b', '[5,6]' ->> '[1]', '{\"a\":1}' ->> NULL, NULL ->> 'a'",
            "SELECT '{\"a\":1}' ->> '$a'",
            "SELECT '[1]' -> '[x]'",
        };
        AssertAllMatch(sql);
    }

    [Fact]
    public void JsonArrayLength_IsZeroForJsonThatIsNotAnArray()
    {
        var sql = new List<string>
        {
            "SELECT json_array_length(5), json_array_length('5'), json_array_length(2.5), json_array_length('[1,2]')",
            "SELECT json_array_length('{\"a\":1}'), json_array_length(NULL), json_array_length('\"x\"'), json_array_length('null')",
            "SELECT json_array_length('[1,[2,3]]', '$[1]'), json_array_length('[1]', '$[5]'), json_array_length('{\"a\":1}', '$.a')",
            "SELECT json_array_length('[1,[2,3]]', '$[#-1]'), json_array_length('[1]', NULL)",
            "SELECT json_array_length('[1]', 'bad')",
            "SELECT json_array_length('[1]', '$.')",
        };
        AssertAllMatch(sql);
    }

    [Fact]
    public void DateTimeFunctions_AcceptJulianDayNumbersAndModifiersLikeSqlite()
    {
        var sql = new List<string>
        {
            "SELECT date(0), date(1), datetime(0.5), date(2451545), datetime(2451545.25), julianday(2451545), date(5373484.4), date(5373484.5), date(-1)",
            "SELECT date('2451545'), date(' 2451545 '), date('2451545.5'), date('1e6'), datetime(1000000.123456)",
            "SELECT julianday('2000-01-01'), julianday('2000-01-01 12:00'), julianday('-4713-11-24 12:00:00'), date('-4713-11-24'), date('0000-01-01')",
            "SELECT date('2023-02-31'), date('2023-02-29', '+0 days'), datetime('2023-02-31 10:00'), date('2024-02-30')",
            "SELECT datetime(1700000000, 'unixepoch'), datetime(1700000000.5, 'unixepoch', 'subsec'), datetime(2451545, 'julianday'), datetime(1700000000, 'auto'), datetime(2451545, 'auto')",
            "SELECT datetime('2451545', 'julianday'), datetime('1700000000', 'unixepoch'), date(2451545, 'unixepoch'), datetime(1700000000, '+1 day', 'unixepoch')",
            "SELECT datetime('2000-01-01', 'unixepoch'), datetime(-1, 'auto'), datetime(1e12, 'auto'), datetime(-210866760001, 'auto')",
            "SELECT datetime('2020-01-31', '+1 month'), datetime('2020-01-31', '+1 month', 'floor'), datetime('2020-01-31', '+1 month', 'ceiling'), date('2020-02-29', '+1 year'), date('2020-02-29', '-1 year', 'floor')",
            "SELECT datetime('2020-01-01 10:20:30', '+1.5 hours'), datetime('2020-01-01', '-90 minutes'), datetime('2020-01-01', '+86400 seconds'), datetime('2020-01-01', '+1.25 days'), datetime('2020-01-01', '+1 years'), datetime('2020-01-01', '+1.5 months')",
            "SELECT datetime('2020-01-01 10:00', '+01:30'), datetime('2020-01-01 10:00', '-01:30:15.5'), datetime('2020-01-01 10:00', '+0001-02-03'), datetime('2020-01-01 10:00', '-0001-02-03 04:05'), datetime('2020-01-01', '+12:00')",
            "SELECT date('2020-01-01', 'weekday 0'), date('2020-01-01', 'weekday 3'), date('2020-01-01', 'weekday 6'), date('2020-01-01', 'weekday 7'), date('2020-01-01', 'weekday 1.5')",
            "SELECT datetime('2020-05-17 13:14:15', 'start of month'), datetime('2020-05-17 13:14:15', 'start of year'), datetime('2020-05-17 13:14:15', 'start of day'), datetime('2020-05-17', 'start of week')",
            "SELECT time('12:30'), time('12:30:45.678'), time('12:30:45.678', 'subsec'), datetime('2020-01-01T10:00:00Z'), datetime('2020-01-01 10:00:00+02:00'), datetime('2020-01-01 10:00:00 -0130')",
            "SELECT datetime('2020-01-01 10:00:00-02:00'), datetime('2020-01-01 24:00'), time('24:00'), date('2020-13-01'), date('2020-1-1'), date('20200101'), date('today'), date('abc'), date('')",
            "SELECT strftime('%Y-%m-%d %H:%M:%S %j %w %u %W %U %V %G %g %s %J %f %e %k %l %I %p %P %R %T %F %%', '2021-01-03 15:04:05.25')",
            "SELECT unixepoch('2020-01-01'), unixepoch('2020-01-01 00:00:00.5', 'subsec'), unixepoch(0), julianday(0.0), julianday('2020-01-01', 'subsec')",
            "SELECT timediff('2020-03-01', '2020-01-15'), timediff('2020-01-15', '2020-03-01 10:00:00.5'), timediff('2021-02-28', '2020-02-29'), timediff(2451545, 2451544.5)",
            "SELECT date('2020-01-01', NULL), date(NULL), date('2020-01-01', 'bogus'), date('2020-01-01', '+1 fortnight'), date('2020-01-01', 'unixepoch')",
            "SELECT datetime(2451545, 'julianday', 'julianday'), datetime(1700000000, 'start of day', 'unixepoch'), date(x'323032302d30312d3031')",
            "SELECT datetime('2020-01-01', '+10000 years'), date('9999-12-31', '+1 day'), datetime(5373484.49999)",
            "SELECT strftime('%Y|%F|%G', '-0005-01-01'), date('-0005-01-01'), datetime(1.5), date(100.25), julianday('1000-01-01')",
            "SELECT strftime('%W %U %V %j', d), strftime('%G-%V', d) FROM (SELECT '2021-01-01' AS d UNION ALL SELECT '2020-12-31' UNION ALL SELECT '2024-12-30' UNION ALL SELECT '2027-01-03') ORDER BY d",
            "SELECT datetime('2020-01-01 10:00:00.9999'), time('10:00:59.9999'), datetime('2020-01-01 10:00:00.5', '+0.5 seconds', 'subsec'), unixepoch('2020-01-01', 'subsec')",
            "SELECT datetime('2020-02-29', '+1 year', 'ceiling'), datetime('2020-03-31', '-1 month'), datetime('2020-03-31', '-1 month', 'floor')",
        };
        AssertAllMatch(sql);
    }

    [Fact]
    public void DateTimeFunctions_NowIsConsistentAcrossFunctions()
    {
        _db.AssertSameRows("SELECT typeof(julianday('now')), length(datetime('now', 'subsec')), length(current_timestamp), length(current_time)");
        _db.AssertSameRows("SELECT datetime(datetime('2020-06-15 12:00', 'localtime'), 'utc'), datetime('2020-06-15 12:00', 'utc', 'localtime')");
    }

    [Theory]
    [InlineData("SELECT abs(-9223372036854775808)", "integer overflow")]
    [InlineData("SELECT substr()", "wrong number of arguments to function substr()")]
    [InlineData("SELECT abs()", "wrong number of arguments to function abs()")]
    [InlineData("SELECT round(1, 2, 3)", "wrong number of arguments to function round()")]
    public void InvalidCalls_FailLikeSqlite(string sql, string message)
    {
        _db.AssertSameError(sql, message);
    }

    [Theory]
    [InlineData("SELECT sum(x) FROM s")]
    [InlineData("SELECT g, sum(x) FROM s GROUP BY g ORDER BY g")]
    [InlineData("SELECT sum(x) FROM s WHERE g = 1")]
    [InlineData("SELECT sum(x), count(*) FROM s")]
    [InlineData("SELECT (SELECT sum(x) FROM s)")]
    public void SumIntegerOverflow_FailsLikeSqlite(string sql)
    {
        _db.ExecBoth("CREATE TABLE s(g, x)", "INSERT INTO s VALUES (1, 9223372036854775807), (1, 1), (2, -5)");
        _db.AssertSameError(sql, "integer overflow");
    }

    [Theory]
    [InlineData("SELECT total(x), avg(x) FROM s")]
    [InlineData("SELECT g, total(x), sum(x) FROM t GROUP BY g ORDER BY g")]
    [InlineData("SELECT sum(x) FROM t")]
    [InlineData("SELECT typeof(sum(x)) FROM t")]
    [InlineData("SELECT sum(x) FROM u")]
    [InlineData("SELECT typeof(sum(x)) FROM u")]
    [InlineData("SELECT g, sum(x), typeof(sum(x)) FROM u GROUP BY g ORDER BY g")]
    public void SumWithoutIntegerOverflowError_MatchesSqlite(string sql)
    {
        _db.ExecBoth(
            "CREATE TABLE s(g, x)", "INSERT INTO s VALUES (1, 9223372036854775807), (1, 1), (2, -5)",
            "CREATE TABLE t(g, x)", "INSERT INTO t VALUES (1, 9223372036854775807), (1, 1), (1, 2.5), (1, 3)",
            "CREATE TABLE u(g, x)", "INSERT INTO u VALUES (1, '12'), (1, 7), (2, 'abc'), (2, 4)");
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT sum(x), total(x), avg(x) FROM r WHERE g = 1")]
    [InlineData("SELECT g, sum(x), total(x), avg(x) FROM r GROUP BY g ORDER BY g")]
    [InlineData("SELECT sum(x), total(x), avg(x) FROM r WHERE g = 2")]
    [InlineData("SELECT sum(x), total(x), avg(x) FROM r WHERE g = 3")]
    [InlineData("SELECT sum(x), total(x), avg(x) FROM r WHERE g = 4")]
    [InlineData("SELECT sum(DISTINCT x), total(DISTINCT x), avg(DISTINCT x) FROM r WHERE g = 1")]
    [InlineData("SELECT avg(x), sum(x) FROM (SELECT 1e100 AS x UNION ALL SELECT 1.0 UNION ALL SELECT -1e100)")]
    [InlineData("SELECT sum(v), total(v), avg(v) FROM i")]
    [InlineData("SELECT avg(v) FROM i WHERE v > 1")]
    [InlineData("SELECT sum(v), total(v), avg(v) FROM big")]
    [InlineData("SELECT total(v), avg(v) FROM wrap")]
    [InlineData("SELECT sum(b), total(b), avg(b) FROM p")]
    [InlineData("SELECT t, sum(b), total(b), avg(b), count(b) FROM p GROUP BY t ORDER BY t")]
    [InlineData("SELECT t, sum(x), avg(x) FROM p JOIN r ON r.g = p.a GROUP BY t ORDER BY t")]
    public void SumTotalAvg_UseCompensatedSummation(string sql)
    {
        _db.ExecBoth(
            "CREATE TABLE r(g, x)",
            "INSERT INTO r VALUES(1, 1e100), (1, 1.0), (1, -1e100), (2, 0.1), (2, 0.2), (2, 0.3), " +
            "(3, 9007199254740993), (3, 1), (4, 1e308), (4, 1e308), (4, -1e308)",
            "CREATE TABLE i(v INTEGER)", "INSERT INTO i VALUES(9007199254740993), (1), (3)",
            "CREATE TABLE big(v)", "INSERT INTO big VALUES(9223372036854775807), (1), (0.5)",
            "CREATE TABLE wrap(v)", "INSERT INTO wrap VALUES(9223372036854775807), (1), (-5)",
            "CREATE TABLE p(a INTEGER PRIMARY KEY, b INTEGER, t TEXT)",
            "INSERT INTO p VALUES(1, 9007199254740993, 'a'), (2, 1, 'a'), (3, 3, 'b')");
        _db.AssertSameRows(sql);
    }

    private string? TrySqliteError(string sql)
    {
        try
        {
            _db.QuerySqlite(sql);
            return null;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            string message = ex.Message;
            int start = message.IndexOf('\'');
            int end = message.LastIndexOf('\'');
            return start >= 0 && end > start ? message[(start + 1)..end] : message;
        }
    }

    private void AssertAllMatch(List<string> statements)
    {
        var failures = new List<string>();
        foreach (string sql in statements)
        {
            try
            {
                string? sqliteError = TrySqliteError(sql);
                if (sqliteError == null)
                    _db.AssertSameRows(sql);
                else
                    _db.AssertSameError(sql, sqliteError);
            }
            catch (Exception ex)
            {
                failures.Add(ex.Message);
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
