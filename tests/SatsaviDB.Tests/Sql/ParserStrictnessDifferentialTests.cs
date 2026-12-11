using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ParserStrictnessDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public ParserStrictnessDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE n(x INTEGER)",
            "INSERT INTO n VALUES (1), (2), (3), (4), (5)",
            "CREATE INDEX n_x ON n(x)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT 1 garbage garbage2", "garbage2")]
    [InlineData("SELECT x FROM n WHERE x = 1 2", "2")]
    [InlineData("SELECT x FROM n ORDER BY x DESC ASC", "ASC")]
    [InlineData("DELETE FROM n WHERE x = 1 x", "x")]
    public void TrailingTokens_AreASyntaxError(string sql, string nearToken)
    {
        string sqliteMessage = _db.SqliteError(sql);
        Assert.Contains("syntax error", sqliteMessage, StringComparison.Ordinal);

        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.Contains($"near \"{nearToken}\": syntax error", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ResultCode.Error, error.ResultCode);
        _db.AssertSameRows("SELECT count(*) FROM n");
    }

    [Fact]
    public void TrailingStatementAfterSemicolon_IsRejectedInsteadOfIgnored()
    {
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, "SELECT 1; DELETE FROM n"));
        Assert.Equal(ResultCode.Error, error.ResultCode);
        Assert.Equal("5", DbHelper.Scalar(_db.Satsavi, "SELECT count(*) FROM n"));
        Assert.Equal("1", DbHelper.Scalar(_db.Satsavi, "SELECT 1;;"));
    }

    [Theory]
    [InlineData("SELECT 5 BETWEEN 1+1 AND 9, 5 BETWEEN 1 AND 2*2, 5 NOT BETWEEN 1+1 AND 9")]
    [InlineData("SELECT 0 BETWEEN 1 AND 2 = 0, 5 BETWEEN 0 AND 9 < 3, 5 BETWEEN 0 = 1 AND 9, 5 BETWEEN 0 < 1 AND 9")]
    [InlineData("SELECT x FROM n WHERE x BETWEEN 1 + 1 AND 2 * 2 ORDER BY x")]
    [InlineData("SELECT 'b' BETWEEN 'a' || '' AND 'c', 5 BETWEEN 1 << 1 AND 3 | 8, 5 BETWEEN 1 AND 9 AND 1")]
    [InlineData("SELECT 9223372036854775807, typeof(9223372036854775807)")]
    [InlineData("SELECT 9223372036854775808, typeof(9223372036854775808), 99999999999999999999")]
    [InlineData("SELECT -9223372036854775808, typeof(-9223372036854775808), -9223372036854775809")]
    [InlineData("SELECT 0x7FFFFFFFFFFFFFFF, 0xFFFFFFFFFFFFFFFF, 0x10")]
    [InlineData("SELECT x FROM n ORDER BY x LIMIT 1, 2")]
    [InlineData("SELECT x FROM n ORDER BY x LIMIT 2 OFFSET 1")]
    [InlineData("SELECT count(*) FROM n INDEXED BY n_x")]
    [InlineData("SELECT count(*) FROM n NOT INDEXED WHERE x > 2")]
    public void Literals_BetweenAndLimit_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void HexLiteralTooBig_FailsLikeSqlite()
    {
        const string sql = "SELECT 0x1FFFFFFFFFFFFFFFF";
        Assert.Contains("hex literal too big: 0x1FFFFFFFFFFFFFFFF", _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.Contains("hex literal too big: 0x1FFFFFFFFFFFFFFFF", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("END")]
    [InlineData("END TRANSACTION")]
    [InlineData("COMMIT TRANSACTION")]
    public void EndTransaction_CommitsLikeSqlite(string commit)
    {
        _db.ExecBoth("BEGIN", "INSERT INTO n VALUES (6)", commit);
        _db.AssertSameRows("SELECT count(*) FROM n");
        _db.ExecBoth("BEGIN", "DELETE FROM n WHERE x = 6", "ROLLBACK");
        _db.AssertSameRows("SELECT count(*) FROM n");
    }

    [Fact]
    public void VacuumInto_FailsExplicitlyAndCreatesNoFile()
    {
        string target = Path.Combine(Path.GetTempPath(), $"satsavi_vacuum_into_{Guid.NewGuid():N}.db");
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(_db.Satsavi, $"VACUUM INTO '{target}'"));
        Assert.Equal("VACUUM INTO is not supported", error.Message);
        Assert.False(File.Exists(target));
        DbHelper.Exec(_db.Satsavi, "VACUUM");
        Assert.Equal("5", DbHelper.Scalar(_db.Satsavi, "SELECT count(*) FROM n"));
    }
}
