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
        if (Environment.GetEnvironmentVariable("SATSAVI_DIFFERENTIAL_ITERATIONS") != null)
            _satsavi.DurabilityMode = SatsaviDurabilityMode.Off;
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

    [Fact]
    public void GeneratedRelationalShapes_MatchSqlite()
    {
        const int seed = 0x51A7;
        var random = new Random(seed);

        for (var iteration = 0; iteration < 200; iteration++)
        {
            var threshold = random.Next(18, 47);
            var upper = random.Next(threshold, 48);
            var department = random.Next(1, 3);
            var limit = random.Next(1, 12);
            var sql = random.Next(10) switch
            {
                0 => $"SELECT id, CASE WHEN note IS NULL THEN 'missing' ELSE note END " +
                     $"FROM diff_users WHERE age BETWEEN {threshold} AND {upper} ORDER BY id LIMIT {limit}",
                1 => $"SELECT u.id, u.age, (SELECT d.label FROM diff_depts d WHERE d.id = u.dept_id) " +
                     $"FROM diff_users u WHERE u.age >= {threshold} ORDER BY u.id LIMIT {limit}",
                2 => $"SELECT u.id, u.name FROM diff_users u " +
                     $"WHERE EXISTS (SELECT 1 FROM diff_depts d WHERE d.id = u.dept_id AND d.id = {department}) " +
                     $"ORDER BY u.id LIMIT {limit}",
                3 => $"WITH filtered AS (SELECT id, age, dept_id FROM diff_users WHERE age >= {threshold}), " +
                     $"projected AS (SELECT id, age * 2 AS doubled FROM filtered WHERE dept_id = {department}) " +
                     $"SELECT id, doubled FROM projected ORDER BY id LIMIT {limit}",
                4 => $"SELECT dept_id, COUNT(*), MIN(age), MAX(age), SUM(age) FROM diff_users " +
                     $"WHERE age <= {upper} GROUP BY dept_id HAVING COUNT(*) >= 1 ORDER BY dept_id",
                5 => $"SELECT id, name, ROW_NUMBER() OVER (PARTITION BY dept_id ORDER BY age, id) " +
                     $"FROM diff_users WHERE age >= {threshold} ORDER BY id LIMIT {limit}",
                6 => $"SELECT u.id, COALESCE(d.label, 'none') FROM diff_users u " +
                     $"LEFT JOIN diff_depts d ON d.id = u.dept_id AND d.id = {department} " +
                     $"WHERE u.age <= {upper} ORDER BY u.id LIMIT {limit}",
                7 => $"SELECT id, age + dept_id, age % 5 FROM diff_users " +
                     $"WHERE (age + dept_id) >= {threshold} ORDER BY id LIMIT {limit}",
                8 => $"SELECT DISTINCT dept_id, note FROM diff_users WHERE age BETWEEN {threshold} AND {upper} " +
                     "ORDER BY dept_id, note",
                _ => $"SELECT u.id, (SELECT COUNT(*) FROM diff_users v " +
                     $"WHERE v.dept_id = u.dept_id AND v.age <= u.age) FROM diff_users u " +
                     $"WHERE u.dept_id = {department} ORDER BY u.id LIMIT {limit}",
            };

            try
            {
                AssertSameRows(sql);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Differential mismatch for seed {seed}, iteration {iteration}. SQL: {sql}{Environment.NewLine}{exception}");
            }
        }
    }

    [Fact]
    public void GeneratedMutationAndQueryCampaign_MatchesSqlite()
    {
        int seed = ReadPositiveEnvironmentInt("SATSAVI_DIFFERENTIAL_SEED", 0x5A75A);
        int iterations = ReadPositiveEnvironmentInt("SATSAVI_DIFFERENTIAL_ITERATIONS", 500);
        var random = new Random(seed);

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            string sql;
            bool query;
            switch (random.Next(8))
            {
                case 0:
                {
                    // Keep the generated state bounded so scheduled campaigns
                    // spend time exploring operations rather than repeatedly
                    // scanning a table that grows with the iteration count.
                    int id = random.Next(10_000, 10_256);
                    int age = random.Next(-100, 151);
                    int department = random.Next(1, 3);
                    string note = random.Next(4) == 0 ? "NULL" : $"'note-{random.Next(7)}'";
                    sql = $"INSERT INTO diff_users VALUES ({id}, 'generated-{id}', {age}, {department}, {note}) " +
                          "ON CONFLICT(id) DO UPDATE SET name=excluded.name, age=excluded.age, " +
                          "dept_id=excluded.dept_id, note=excluded.note";
                    query = false;
                    break;
                }
                case 1:
                {
                    int modulus = random.Next(2, 11);
                    int remainder = random.Next(modulus);
                    int delta = random.Next(-5, 6);
                    sql = $"UPDATE diff_users SET age = age + ({delta}) WHERE (id % {modulus}) = {remainder}";
                    query = false;
                    break;
                }
                case 2:
                {
                    int modulus = random.Next(3, 13);
                    int remainder = random.Next(modulus);
                    sql = $"DELETE FROM diff_users WHERE id >= 10000 AND (id % {modulus}) = {remainder}";
                    query = false;
                    break;
                }
                case 3:
                {
                    int threshold = random.Next(-100, 151);
                    sql = $"SELECT id, age, dept_id, note FROM diff_users WHERE age >= {threshold} ORDER BY id";
                    query = true;
                    break;
                }
                case 4:
                {
                    int lower = random.Next(-100, 101);
                    int upper = random.Next(lower, 151);
                    sql = $"SELECT dept_id, COUNT(*), MIN(age), MAX(age), SUM(age) FROM diff_users " +
                          $"WHERE age BETWEEN {lower} AND {upper} GROUP BY dept_id ORDER BY dept_id";
                    query = true;
                    break;
                }
                case 5:
                {
                    int department = random.Next(1, 3);
                    sql = "WITH filtered AS (SELECT id, age, dept_id FROM diff_users), " +
                          $"selected AS (SELECT id, age FROM filtered WHERE dept_id = {department}) " +
                          "SELECT id, age FROM selected ORDER BY age, id LIMIT 25";
                    query = true;
                    break;
                }
                case 6:
                {
                    int threshold = random.Next(-100, 151);
                    sql = "SELECT u.id, d.label FROM diff_users u " +
                          "LEFT JOIN diff_depts d ON d.id = u.dept_id " +
                          $"WHERE u.age < {threshold} ORDER BY u.id LIMIT 50";
                    query = true;
                    break;
                }
                default:
                    sql = "SELECT id, age, ROW_NUMBER() OVER (PARTITION BY dept_id ORDER BY age, id) " +
                          "FROM diff_users ORDER BY id LIMIT 50";
                    query = true;
                    break;
            }

            try
            {
                if (query)
                {
                    AssertSameRows(sql);
                }
                else
                {
                    DbHelper.Exec(_satsavi, sql);
                    ExecSqlite(sql);
                    AssertSameRows("SELECT id, name, age, dept_id, note FROM diff_users ORDER BY id");
                }
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Differential campaign failed for seed {seed}, iteration {iteration}. SQL: {sql}" +
                    $"{Environment.NewLine}{exception}");
            }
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

    private static int ReadPositiveEnvironmentInt(string name, int fallback)
    {
        string? text = Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
    }
}
