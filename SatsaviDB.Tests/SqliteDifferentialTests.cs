using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SqliteDifferentialTests : IDisposable
{
    private readonly SatsaviConnection _satsavi = DbHelper.OpenTemporaryFile();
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
    [InlineData("SELECT u.id, d.label FROM diff_users u JOIN diff_depts d ON d.id = u.dept_id AND (u.age % 2) = (d.id % 2) ORDER BY u.id")]
    [InlineData("WITH adults AS (SELECT id, dept_id FROM diff_users WHERE age >= 30) SELECT dept_id, COUNT(*) FROM adults GROUP BY dept_id ORDER BY dept_id")]
    [InlineData("SELECT id, json_extract(json_object('age', age), '$.age') FROM diff_users WHERE id <= 4 ORDER BY id")]
    [InlineData("SELECT age, id FROM diff_users WHERE age BETWEEN 20 AND 40 ORDER BY age, id LIMIT 10")]
    public void DeterministicQueries_MatchSqlite(string sql)
    {
        var satsaviRows = DbHelper.Query(_satsavi, sql);
        var sqliteRows = QuerySqlite(sql);

        Assert.Equal(sqliteRows, satsaviRows);
    }

    [Fact]
    public void GeneratedPredicateQueries_MatchSqlite()
    {
        var random = new Random(1729);
        var predicates = new[]
        {
            "age < {0}",
            "age <= {0}",
            "age > {0}",
            "age >= {0}",
            "age = {0}",
            "dept_id = {1}",
            "note IS NULL",
            "note IS NOT NULL",
            "age BETWEEN {0} AND {2}",
            "age IN ({0}, {2}, 41)",
            "(age >= {0} AND dept_id = {1})",
            "(age <= {2} OR note IS NULL)",
        };

        for (int i = 0; i < 80; i++)
        {
            int a = random.Next(18, 45);
            int b = random.Next(1, 3);
            int c = random.Next(a, 48);
            string predicate = string.Format(CultureInfo.InvariantCulture, predicates[random.Next(predicates.Length)], a, b, c);
            string projection = random.Next(3) switch
            {
                0 => "id",
                1 => "id, name",
                _ => "id, age, dept_id",
            };
            string limit = random.Next(4) == 0 ? $" LIMIT {random.Next(0, 6)}" : "";
            string sql = $"SELECT {projection} FROM diff_users WHERE {predicate} ORDER BY id{limit}";

            AssertSameRows(sql);
        }
    }

    private void SeedBoth()
    {
        var setup = new List<string>
        {
            "CREATE TABLE diff_users(id INTEGER PRIMARY KEY, name TEXT, age INTEGER, dept_id INTEGER, note TEXT)",
            "CREATE INDEX idx_diff_users_age ON diff_users(age)",
            "CREATE INDEX idx_diff_users_note ON diff_users(note)",
            "CREATE TABLE diff_depts(id INTEGER PRIMARY KEY, label TEXT)",
            "INSERT INTO diff_depts VALUES (1, 'eng')",
            "INSERT INTO diff_depts VALUES (2, 'ops')",
        };

        var names = new[] { "Alice", "Bob", "Cara", "Dino", "Eve", "Finn", "Gio", "Hana" };
        for (int i = 1; i <= 32; i++)
        {
            string name = $"{names[(i - 1) % names.Length]}-{i}";
            int age = 18 + ((i * 7) % 29);
            int deptId = (i % 2) + 1;
            string note = i % 4 == 0 ? "NULL" : $"'{(i % 3 == 0 ? "new" : "active")}'";
            setup.Add($"INSERT INTO diff_users VALUES ({i}, '{name}', {age}, {deptId}, {note})");
        }

        foreach (var sql in setup)
        {
            DbHelper.Exec(_satsavi, sql);
            ExecSqlite(sql);
        }
    }

    private void AssertSameRows(string sql)
    {
        var satsaviRows = DbHelper.Query(_satsavi, sql);
        var sqliteRows = QuerySqlite(sql);

        Assert.Equal(sqliteRows, satsaviRows);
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
