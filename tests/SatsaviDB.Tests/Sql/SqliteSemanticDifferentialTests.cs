using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

/// <summary>
/// Qualifies value semantics and relational multiplicity against the shared
/// SatsaviDB/SQLite dialect. Keep every mismatch as a permanent regression.
/// </summary>
public sealed class SqliteSemanticDifferentialTests : IDisposable
{
    private readonly SatsaviConnection _satsavi = DbHelper.OpenTemporaryFile();
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");

    public SqliteSemanticDifferentialTests()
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
    [InlineData("SELECT COUNT(*), COUNT(i), COUNT(DISTINCT i), SUM(i), AVG(i), MIN(i), MAX(i) FROM sem_values")]
    [InlineData("SELECT SUM(DISTINCT i), TOTAL(DISTINCT i), AVG(DISTINCT i), MIN(DISTINCT i), MAX(DISTINCT i) FROM sem_values")]
    [InlineData("SELECT COUNT(*), COUNT(i), COUNT(DISTINCT i), SUM(i), AVG(i), MIN(i), MAX(i) FROM sem_values WHERE id < 0")]
    [InlineData("SELECT grp, COUNT(*), COUNT(i), COUNT(DISTINCT i), SUM(i), AVG(i), MIN(i), MAX(i) FROM sem_values GROUP BY grp ORDER BY grp")]
    [InlineData("SELECT grp, SUM(DISTINCT i), AVG(DISTINCT i) FROM sem_values GROUP BY grp ORDER BY grp")]
    [InlineData("SELECT SUM(DISTINCT i), AVG(DISTINCT i) FROM sem_values WHERE i >= 0")]
    [InlineData("SELECT grp, COUNT(*) FROM sem_values GROUP BY grp HAVING COUNT(i) = 0 ORDER BY grp")]
    [InlineData("SELECT grp FROM sem_values GROUP BY grp HAVING COUNT(DISTINCT i) >= 1 ORDER BY grp")]
    [InlineData("SELECT DISTINCT i FROM sem_values ORDER BY i")]
    [InlineData("SELECT id FROM sem_values WHERE i = NULL ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE i <> NULL ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE i IS NULL ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE NOT (i = 10) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE i IN (10, NULL) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE i NOT IN (10, NULL) ORDER BY id")]
    [InlineData("SELECT id, i = 10, NOT (i = 10), i <> 10, (i = 10 OR i IS NULL), (i = 10 AND i IS NULL) FROM sem_values ORDER BY id")]
    [InlineData("SELECT id, CASE WHEN i = 10 THEN 'ten' WHEN i IS NULL THEN 'missing' ELSE 'other' END FROM sem_values ORDER BY id")]
    [InlineData("SELECT l.id, r.id FROM sem_left l JOIN sem_right r ON l.k = r.k ORDER BY l.id, r.id")]
    [InlineData("SELECT l.id, r.id FROM sem_left l LEFT JOIN sem_right r ON l.k = r.k ORDER BY l.id, r.id")]
    [InlineData("SELECT l.id, r.id FROM sem_left l FULL OUTER JOIN sem_right r ON l.k = r.k ORDER BY l.id, r.id")]
    [InlineData("SELECT i FROM sem_values UNION ALL SELECT k FROM sem_right ORDER BY 1")]
    [InlineData("SELECT i FROM sem_values UNION SELECT k FROM sem_right ORDER BY 1")]
    [InlineData("SELECT i FROM sem_values INTERSECT SELECT k FROM sem_right ORDER BY 1")]
    [InlineData("SELECT i FROM sem_values EXCEPT SELECT k FROM sem_right ORDER BY 1")]
    [InlineData("SELECT id, (SELECT COUNT(*) FROM sem_right r WHERE r.k = v.grp) FROM sem_values v ORDER BY id")]
    [InlineData("SELECT id FROM sem_values v WHERE EXISTS (SELECT 1 FROM sem_right r WHERE r.k = v.grp) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE grp IN (SELECT k FROM sem_right) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE i NOT IN (SELECT k FROM sem_right) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE grp IN (SELECT k FROM sem_right WHERE id < 0) ORDER BY id")]
    [InlineData("SELECT id FROM sem_values WHERE grp NOT IN (SELECT k FROM sem_right WHERE id < 0) ORDER BY id")]
    [InlineData("SELECT 5 / 2, 5.0 / 2, 5 % 2, 1 / 0, 1.0 / 0.0")]
    [InlineData("SELECT CAST('12' AS INTEGER), CAST(12 AS TEXT), COALESCE(NULL, 7), NULLIF(3, 3)")]
    public void HighRiskSemanticQueries_MatchSqlite(string sql)
    {
        AssertSameRows(sql);
    }

    [Fact]
    public void PreparedNullIntegerAndTextParameters_MatchSqlite()
    {
        const string integerSql =
            "SELECT id, i, t FROM sem_values WHERE i = ?1 OR (i IS NULL AND ?1 IS NULL) ORDER BY id";
        foreach (object? value in new object?[] { null, -5L, 0L, 10L, 999L })
            Assert.Equal(QuerySqlite(integerSql, value), QuerySatsavi(integerSql, value));

        const string textSql =
            "SELECT id, i, t FROM sem_values WHERE t = ?1 OR (t IS NULL AND ?1 IS NULL) ORDER BY id";
        foreach (object? value in new object?[] { null, string.Empty, "a", "B", "missing" })
            Assert.Equal(QuerySqlite(textSql, value), QuerySatsavi(textSql, value));
    }

    [Fact]
    public void CreatingIndexes_DoesNotChangeQueryResults()
    {
        string[] queries =
        {
            "SELECT id, grp, i, t FROM sem_values WHERE i >= -5 OR i IS NULL ORDER BY id",
            "SELECT grp, COUNT(*), COUNT(DISTINCT i), SUM(i) FROM sem_values GROUP BY grp ORDER BY grp",
            "SELECT l.id, r.id FROM sem_left l LEFT JOIN sem_right r ON l.k = r.k ORDER BY l.id, r.id",
            "SELECT id FROM sem_values v WHERE EXISTS (SELECT 1 FROM sem_right r WHERE r.k = v.grp) ORDER BY id",
            "SELECT id FROM sem_values WHERE i = NULL ORDER BY id",
        };

        var before = new List<List<string[]>>();
        foreach (string sql in queries)
        {
            AssertSameRows(sql);
            before.Add(DbHelper.Query(_satsavi, sql));
        }

        ExecBoth("CREATE INDEX idx_sem_values_i ON sem_values(i)");
        ExecBoth("CREATE INDEX idx_sem_values_grp ON sem_values(grp)");
        ExecBoth("CREATE INDEX idx_sem_left_k ON sem_left(k)");
        ExecBoth("CREATE INDEX idx_sem_right_k ON sem_right(k)");

        for (int i = 0; i < queries.Length; i++)
        {
            AssertSameRows(queries[i]);
            Assert.Equal(before[i], DbHelper.Query(_satsavi, queries[i]));
        }
    }

    [Fact]
    public void GeneratedNullAggregateAndJoinQueries_MatchSqlite()
    {
        int seed = ReadPositiveEnvironmentInt("SATSAVI_SEMANTIC_SEED", 0x51A7);
        int iterations = ReadPositiveEnvironmentInt("SATSAVI_SEMANTIC_ITERATIONS", 250);
        var random = new Random(seed);

        for (int iteration = 0; iteration < iterations; iteration++)
        {
            int threshold = random.Next(-8, 14);
            // Keep expensive defect-class queries deterministic and frequent enough
            // to qualify without making the million-iteration gate impractical.
            // This executes the nullable window-partition regression exactly once
            // per 1,000 semantic iterations (1,000 times in the release gate).
            int choice = iteration % 1000 == 0 ? 6 : random.Next(6);
            string sql = choice switch
            {
                0 => $"SELECT id, i FROM sem_values WHERE i < {threshold} OR i IS NULL ORDER BY id",
                1 => $"SELECT COUNT(*), COUNT(i), COUNT(DISTINCT i), SUM(i), AVG(i) FROM sem_values WHERE i >= {threshold}",
                2 => $"SELECT grp, COUNT(*), MIN(i), MAX(i) FROM sem_values WHERE id <= {random.Next(0, 9)} GROUP BY grp ORDER BY grp",
                3 => $"SELECT l.id, r.id FROM sem_left l LEFT JOIN sem_right r ON l.k = r.k AND r.id >= {random.Next(8, 16)} ORDER BY l.id, r.id",
                4 => $"SELECT id FROM sem_values v WHERE EXISTS (SELECT 1 FROM sem_right r WHERE r.k = v.grp AND r.id >= {random.Next(8, 16)}) ORDER BY id",
                5 => $"SELECT DISTINCT CASE WHEN i < {threshold} THEN NULL ELSE i END FROM sem_values ORDER BY 1",
                _ => "SELECT id, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY i, id) FROM sem_values ORDER BY id",
            };

            try
            {
                AssertSameRows(sql);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Semantic differential campaign failed for seed {seed}, iteration {iteration}. SQL: {sql}" +
                    $"{Environment.NewLine}{exception}");
            }
        }
    }

    private void SeedBoth()
    {
        string[] setup =
        {
            "CREATE TABLE sem_values(id INTEGER PRIMARY KEY, grp INTEGER, i INTEGER, r REAL, t TEXT)",
            "INSERT INTO sem_values VALUES (1, 1, 10, 1.5, 'a')",
            "INSERT INTO sem_values VALUES (2, 1, 10, NULL, 'a')",
            "INSERT INTO sem_values VALUES (3, 1, NULL, 2.5, NULL)",
            "INSERT INTO sem_values VALUES (4, 2, -5, 0.0, 'B')",
            "INSERT INTO sem_values VALUES (5, 2, 0, 3.25, '')",
            "INSERT INTO sem_values VALUES (6, NULL, NULL, NULL, NULL)",
            "CREATE TABLE sem_left(id INTEGER PRIMARY KEY, k INTEGER, label TEXT)",
            "INSERT INTO sem_left VALUES (1, 1, 'l1')",
            "INSERT INTO sem_left VALUES (2, 1, 'l2')",
            "INSERT INTO sem_left VALUES (3, 2, 'l3')",
            "INSERT INTO sem_left VALUES (4, NULL, 'ln')",
            "INSERT INTO sem_left VALUES (5, 4, 'l4')",
            "CREATE TABLE sem_right(id INTEGER PRIMARY KEY, k INTEGER, label TEXT)",
            "INSERT INTO sem_right VALUES (10, 1, 'r1')",
            "INSERT INTO sem_right VALUES (11, 1, 'r2')",
            "INSERT INTO sem_right VALUES (12, 3, 'r3')",
            "INSERT INTO sem_right VALUES (13, NULL, 'rn')",
        };

        foreach (string sql in setup)
            ExecBoth(sql);
    }

    private void ExecBoth(string sql)
    {
        DbHelper.Exec(_satsavi, sql);
        using var command = _sqlite.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void AssertSameRows(string sql)
    {
        Assert.Equal(QuerySqlite(sql), DbHelper.Query(_satsavi, sql));
    }

    private List<string[]> QuerySatsavi(string sql, object? parameter)
    {
        using var command = _satsavi.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("?1", parameter);
        command.Prepare();

        var rows = new List<string[]>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var columns = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns[i] = reader.GetColumnType(i) switch
                {
                    ColumnType.Null => "null",
                    ColumnType.Integer => reader.GetInt64(i).ToString(CultureInfo.InvariantCulture),
                    ColumnType.Float => FormatDouble(reader.GetDouble(i)),
                    ColumnType.Text => reader.GetString(i) ?? "null",
                    ColumnType.Blob => "(blob)",
                    _ => "null",
                };
            }
            rows.Add(columns);
        }
        return rows;
    }

    private List<string[]> QuerySqlite(string sql, object? parameter = null)
    {
        using var command = _sqlite.CreateCommand();
        command.CommandText = sql;
        if (sql.Contains("?1", StringComparison.Ordinal))
            command.Parameters.AddWithValue("?1", parameter ?? DBNull.Value);

        var rows = new List<string[]>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var columns = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                columns[i] = FormatSqliteValue(reader.GetValue(i));
            rows.Add(columns);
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

        string text = value.ToString("G15", CultureInfo.InvariantCulture);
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
