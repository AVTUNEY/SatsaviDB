using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SqliteDifferentialTests : IDisposable
{
    private readonly SatsaviConnection _satsavi = DbHelper.OpenMemory();
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");

    public SqliteDifferentialTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _sqlite.Open();
        SeedBoth();
    }

    public void Dispose()
    {
        _satsavi.Dispose();
        _sqlite.Dispose();
    }

    [Theory]
    [InlineData("SELECT id, name, age FROM diff_users ORDER BY id")]
    [InlineData("SELECT id, name FROM diff_users WHERE age BETWEEN 20 AND 40 ORDER BY id")]
    [InlineData("SELECT id FROM diff_users WHERE note IS NULL ORDER BY id")]
    [InlineData("SELECT id FROM diff_users WHERE age IN (19, 30, 41) ORDER BY id")]
    [InlineData("SELECT name FROM diff_users WHERE age > 20 ORDER BY name LIMIT 2")]
    [InlineData("SELECT age, COUNT(*), SUM(id) FROM diff_users GROUP BY age ORDER BY age")]
    [InlineData("SELECT u.id, d.label FROM diff_users u JOIN diff_depts d ON d.id = u.dept_id ORDER BY u.id")]
    public void DeterministicQueries_MatchSqlite(string sql)
    {
        var satsaviRows = DbHelper.Query(_satsavi, sql);
        var sqliteRows = QuerySqlite(sql);

        Assert.Equal(sqliteRows, satsaviRows);
    }

    private void SeedBoth()
    {
        string[] setup =
        {
            "CREATE TABLE diff_users(id INTEGER PRIMARY KEY, name TEXT, age INTEGER, dept_id INTEGER, note TEXT)",
            "CREATE INDEX idx_diff_users_age ON diff_users(age)",
            "CREATE INDEX idx_diff_users_note ON diff_users(note)",
            "CREATE TABLE diff_depts(id INTEGER PRIMARY KEY, label TEXT)",
            "INSERT INTO diff_depts VALUES (1, 'eng')",
            "INSERT INTO diff_depts VALUES (2, 'ops')",
            "INSERT INTO diff_users VALUES (1, 'Alice', 30, 1, 'active')",
            "INSERT INTO diff_users VALUES (2, 'Bob', 41, 2, NULL)",
            "INSERT INTO diff_users VALUES (3, 'Cara', 19, 1, 'new')",
            "INSERT INTO diff_users VALUES (4, 'Dino', 30, 2, NULL)",
        };

        foreach (var sql in setup)
        {
            DbHelper.Exec(_satsavi, sql);
            ExecSqlite(sql);
        }
    }

    private void ExecSqlite(string sql)
    {
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string[]> QuerySqlite(string sql)
    {
        var rows = new List<string[]>();
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cols = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                cols[i] = FormatSqliteValue(reader.GetValue(i));
            rows.Add(cols);
        }

        return rows;
    }

    private static string FormatSqliteValue(object? value)
    {
        return value switch
        {
            null or DBNull => "null",
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            int integer => integer.ToString(CultureInfo.InvariantCulture),
            double real => FormatDouble(real),
            float real => FormatDouble(real),
            string text => text,
            byte[] => "(blob)",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
        };
    }

    private static string FormatDouble(double value)
    {
        if (double.IsInfinity(value))
            return value > 0 ? "Inf" : "-Inf";
        if (double.IsNaN(value))
            return "NaN";

        var text = value.ToString("G15", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e') &&
            !text.Contains('N') && !text.Contains('I'))
            text += ".0";
        return text;
    }
}
