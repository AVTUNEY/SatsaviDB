using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ParameterizedRangeCountDifferentialTests : IDisposable
{
    private const string CountSql = "SELECT COUNT(*) FROM r WHERE category = ?1 AND amount >= ?2 AND amount < ?3";
    private const string GeneralSql = "SELECT COUNT(*) FROM r WHERE category = ?1 AND amount COLLATE BINARY >= ?2 AND amount COLLATE BINARY < ?3";
    private readonly SatsaviConnection _satsavi = DbHelper.OpenTemporaryFile();
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");

    public ParameterizedRangeCountDifferentialTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _sqlite.Open();
        var setup = new List<string>
        {
            "CREATE TABLE r(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, label TEXT)",
        };
        for (int i = 0; i < 200; i++)
        {
            string amount = (i % 13) switch
            {
                0 => "NULL",
                1 => (i * 7 % 50).ToString(CultureInfo.InvariantCulture) + ".5",
                2 => "'x" + i.ToString(CultureInfo.InvariantCulture) + "'",
                _ => (i * 7 % 50).ToString(CultureInfo.InvariantCulture),
            };
            string category = i % 17 == 0 ? "NULL" : (i % 4).ToString(CultureInfo.InvariantCulture);
            setup.Add($"INSERT INTO r VALUES ({i}, {category}, {amount}, 'l{i}')");
        }
        setup.Add("CREATE INDEX r_category_amount ON r(category, amount)");
        foreach (string sql in setup)
        {
            DbHelper.Exec(_satsavi, sql);
            using var command = _sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        _satsavi.Dispose();
        _sqlite.Dispose();
    }

    public static IEnumerable<object?[]> Bounds() => new[]
    {
        new object?[] { 1L, 0L, 30L },
        new object?[] { 2L, 10L, 20L },
        new object?[] { 3L, -5L, 100L },
        new object?[] { 1L, 20L, 10L },
        new object?[] { 1L, null, 30L },
        new object?[] { 1L, 0L, null },
        new object?[] { null, 0L, 30L },
        new object?[] { "1", "0", "30" },
        new object?[] { 1L, 5.5, 30.25 },
        new object?[] { 1L, "x", "y" },
        new object?[] { 1L, 0L, "x" },
        new object?[] { "1", "10", "x" },
        new object?[] { 0L, long.MinValue, long.MaxValue },
    };

    [Theory]
    [MemberData(nameof(Bounds))]
    public void ParameterizedRangeCount_MatchesSqliteAndGeneralPath(object? category, object? lower, object? upper)
    {
        long expected = QuerySqlite(CountSql, category, lower, upper);
        Assert.True(expected == QuerySatsavi(CountSql, category, lower, upper), "fast path");
        Assert.True(expected == QuerySatsavi(GeneralSql, category, lower, upper), "general path");
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM r WHERE category = 1 AND amount + 0 >= 0 AND amount + 0 < 30")]
    [InlineData("SELECT COUNT(*) FROM r WHERE category = 1 AND amount * 1 < 30")]
    [InlineData("SELECT COUNT(*) FROM r WHERE category = 1 AND amount >= 0 AND amount < 30 AND label <> 'l5'")]
    [InlineData("SELECT COUNT(*) FROM r WHERE category = 2 AND length(label) > 2")]
    [InlineData("SELECT COUNT(*) FROM r WHERE category = 1 AND amount >= 0 AND amount < 30")]
    public void IndexedCountWithResidualPredicates_MatchesSqlite(string sql)
    {
        Assert.Equal(QuerySqlite(sql, null, null, null), QuerySatsavi(sql, null, null, null));
    }

    [Fact]
    public void ParameterizedRangeCount_UsesIndexCountRange()
    {
        using var command = _satsavi.CreateCommand();
        command.CommandText = "EXPLAIN " + CountSql;
        using var reader = command.ExecuteReader();
        bool found = false;
        while (reader.Read())
            found |= string.Equals(reader.GetString(1), "IndexCountRange", StringComparison.Ordinal);
        Assert.True(found);
    }

    private long QuerySatsavi(string sql, object? a, object? b, object? c)
    {
        using var command = _satsavi.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("?1", a);
        command.Parameters.AddWithValue("?2", b);
        command.Parameters.AddWithValue("?3", c);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private long QuerySqlite(string sql, object? a, object? b, object? c)
    {
        using var command = _sqlite.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("?1", a ?? DBNull.Value);
        command.Parameters.AddWithValue("?2", b ?? DBNull.Value);
        command.Parameters.AddWithValue("?3", c ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
