using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SemanticDurabilityDifferentialTests
{
    [Fact]
    public void SemanticCorpus_MatchesSqlite_AcrossReopenCheckpointAndMoreWrites()
    {
        SQLitePCL.Batteries_V2.Init();
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_SemanticDurability_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "semantic.satsavi");
        Directory.CreateDirectory(directory);

        try
        {
            using var sqlite = new SqliteConnection("Data Source=:memory:");
            sqlite.Open();

            using (var connection = Open(path))
            {
                Seed(connection, sqlite);
                AssertCorpusMatches(connection, sqlite, "initial writes");
            }

            using (var reopened = Open(path, verifyIntegrity: true))
            {
                AssertCorpusMatches(reopened, sqlite, "first reopen");

                ExecBoth(reopened, sqlite, "INSERT INTO durable_values VALUES (7, 2, 10, NULL, 'a')");
                ExecBoth(reopened, sqlite, "UPDATE durable_values SET i = NULL, t = NULL WHERE id = 5");
                ExecBoth(reopened, sqlite, "DELETE FROM durable_values WHERE id = 4");
                ExecBoth(reopened, sqlite, "INSERT INTO durable_right VALUES (14, 2, 'r4')");
                AssertCorpusMatches(reopened, sqlite, "writes after reopen");

                reopened.Checkpoint(SatsaviCheckpointMode.Truncate);
                AssertCorpusMatches(reopened, sqlite, "truncate checkpoint");
            }

            using (var afterCheckpoint = Open(path, verifyIntegrity: true))
            {
                AssertCorpusMatches(afterCheckpoint, sqlite, "reopen after checkpoint");
                DbHelper.Query(afterCheckpoint, "PRAGMA integrity_check");
            }
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Theory]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalHeaderWrite, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalRecordWrite, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalSync, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabaseSync, false)]
    [InlineData("delete", (int)PagerCrashPoint.BeforeJournalDelete, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalDelete, true)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameHeaderWrite, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameDataWrite, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalSync, true)]
    public void SemanticCorpus_MatchesSqlite_AfterInterruptedCommit(
        string journalMode,
        int crashPointValue,
        bool transactionCommitted)
    {
        SQLitePCL.Batteries_V2.Init();
        var crashPoint = (PagerCrashPoint)crashPointValue;
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_SemanticCrash_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "semantic.satsavi");
        Directory.CreateDirectory(directory);
        SatsaviConnection? connection = null;

        try
        {
            using var sqlite = new SqliteConnection("Data Source=:memory:");
            sqlite.Open();

            connection = Open(path);
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            Seed(connection, sqlite);
            if (journalMode == "wal")
                connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            AssertCorpusMatches(connection, sqlite, $"{journalMode} baseline");

            PagerCrashInjection.Configure(point => point == crashPoint);
            var exception = Assert.Throws<PagerCrashInjectionException>(() =>
                ApplyMutation(connection));
            Assert.Equal(crashPoint, exception.Point);
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;

            if (transactionCommitted)
                ApplyMutation(sqlite);

            using var recovered = Open(path, verifyIntegrity: true);
            AssertCorpusMatches(recovered, sqlite,
                $"{journalMode} recovery after {crashPoint}");
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointPageWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointDbSync)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointHeaderWrite)]
    public void SemanticCorpus_MatchesSqlite_AfterInterruptedWalCheckpoint(int crashPointValue)
    {
        SQLitePCL.Batteries_V2.Init();
        var crashPoint = (PagerCrashPoint)crashPointValue;
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_SemanticCheckpointCrash_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "semantic.satsavi");
        Directory.CreateDirectory(directory);
        SatsaviConnection? connection = null;

        try
        {
            using var sqlite = new SqliteConnection("Data Source=:memory:");
            sqlite.Open();

            connection = Open(path);
            DbHelper.Exec(connection, "PRAGMA journal_mode=wal");
            Seed(connection, sqlite);
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            ApplyMutation(connection);
            ApplyMutation(sqlite);
            AssertCorpusMatches(connection, sqlite, "before interrupted WAL checkpoint");

            PagerCrashInjection.Configure(point => point == crashPoint);
            var exception = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Query(connection, "PRAGMA wal_checkpoint"));
            Assert.Equal(crashPoint, exception.Point);
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;

            using var recovered = Open(path, verifyIntegrity: true);
            AssertCorpusMatches(recovered, sqlite,
                $"recovery after {crashPoint}");
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static SatsaviConnection Open(string path, bool verifyIntegrity = false)
    {
        var connection = new SatsaviConnection(path)
        {
            VerifyIntegrityOnOpen = verifyIntegrity,
        };
        connection.WalAutoCheckpoint = 0;
        connection.Open();
        return connection;
    }

    private static void Seed(SatsaviConnection satsavi, SqliteConnection sqlite)
    {
        string[] statements =
        {
            "CREATE TABLE durable_values(id INTEGER PRIMARY KEY, grp INTEGER, i INTEGER, r REAL, t TEXT)",
            "CREATE TABLE durable_right(id INTEGER PRIMARY KEY, k INTEGER, label TEXT)",
            "CREATE INDEX idx_durable_values_i ON durable_values(i)",
            "CREATE INDEX idx_durable_values_grp ON durable_values(grp)",
            "CREATE INDEX idx_durable_right_k ON durable_right(k)",
            "INSERT INTO durable_values VALUES (1, 1, 10, 1.5, 'a')",
            "INSERT INTO durable_values VALUES (2, 1, 10, NULL, 'a')",
            "INSERT INTO durable_values VALUES (3, 1, NULL, 2.5, NULL)",
            "INSERT INTO durable_values VALUES (4, 2, -5, 0.0, 'B')",
            "INSERT INTO durable_values VALUES (5, 2, 0, 3.25, '')",
            "INSERT INTO durable_values VALUES (6, NULL, NULL, NULL, NULL)",
            "INSERT INTO durable_right VALUES (10, 1, 'r1')",
            "INSERT INTO durable_right VALUES (11, 1, 'r2')",
            "INSERT INTO durable_right VALUES (12, 3, 'r3')",
            "INSERT INTO durable_right VALUES (13, NULL, 'rn')",
        };

        foreach (string statement in statements)
            ExecBoth(satsavi, sqlite, statement);
    }

    private static void ApplyMutation(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO durable_values VALUES (7, 2, 10, NULL, 'a')");
        DbHelper.Exec(connection, "UPDATE durable_values SET i = NULL, t = NULL WHERE id = 5");
        DbHelper.Exec(connection, "DELETE FROM durable_values WHERE id = 4");
        DbHelper.Exec(connection, "INSERT INTO durable_right VALUES (14, 2, 'r4')");
        DbHelper.Exec(connection, "COMMIT");
    }

    private static void ApplyMutation(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        string[] statements =
        {
            "INSERT INTO durable_values VALUES (7, 2, 10, NULL, 'a')",
            "UPDATE durable_values SET i = NULL, t = NULL WHERE id = 5",
            "DELETE FROM durable_values WHERE id = 4",
            "INSERT INTO durable_right VALUES (14, 2, 'r4')",
        };

        foreach (string sql in statements)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void AssertCorpusMatches(
        SatsaviConnection satsavi,
        SqliteConnection sqlite,
        string boundary)
    {
        string[] queries =
        {
            "SELECT id, grp, i, r, t FROM durable_values ORDER BY id",
            "SELECT COUNT(*), COUNT(i), COUNT(DISTINCT i), SUM(DISTINCT i), TOTAL(DISTINCT i), AVG(DISTINCT i), MIN(i), MAX(i) FROM durable_values",
            "SELECT grp, COUNT(*), COUNT(DISTINCT i), SUM(i), AVG(i) FROM durable_values GROUP BY grp ORDER BY grp",
            "SELECT id, i = 10, NOT (i = 10), (i = 10 OR i IS NULL), (i = 10 AND i IS NULL) FROM durable_values ORDER BY id",
            "SELECT id FROM durable_values WHERE i IN (10, NULL) ORDER BY id",
            "SELECT id FROM durable_values WHERE i NOT IN (10, NULL) ORDER BY id",
            "SELECT id FROM durable_values WHERE grp IN (SELECT k FROM durable_right) ORDER BY id",
            "SELECT id FROM durable_values WHERE i NOT IN (SELECT k FROM durable_right) ORDER BY id",
            "SELECT v.id, r.id FROM durable_values v LEFT JOIN durable_right r ON v.grp = r.k ORDER BY v.id, r.id",
            "SELECT id, (SELECT COUNT(*) FROM durable_right r WHERE r.k = v.grp) FROM durable_values v ORDER BY id",
            "SELECT id, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY i, id) FROM durable_values ORDER BY id",
            "SELECT i FROM durable_values UNION SELECT k FROM durable_right ORDER BY 1",
        };

        foreach (string query in queries)
        {
            try
            {
                Assert.Equal(QuerySqlite(sqlite, query), DbHelper.Query(satsavi, query));
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Semantic durability mismatch at '{boundary}'. SQL: {query}" +
                    $"{Environment.NewLine}{exception}");
            }
        }
    }

    private static void ExecBoth(SatsaviConnection satsavi, SqliteConnection sqlite, string sql)
    {
        DbHelper.Exec(satsavi, sql);
        using var command = sqlite.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string[]> QuerySqlite(SqliteConnection sqlite, string sql)
    {
        var rows = new List<string[]>();
        using var command = sqlite.CreateCommand();
        command.CommandText = sql;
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
}
