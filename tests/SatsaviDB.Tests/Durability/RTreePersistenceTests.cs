using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RTreePersistenceTests : IDisposable
{
    private const string AllRows = "SELECT id, x0, x1 FROM r ORDER BY id";
    private readonly string _tempDir;
    private readonly string _path;

    public RTreePersistenceTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "rtree.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Theory]
    [InlineData("delete", "rtree")]
    [InlineData("wal", "rtree")]
    [InlineData("delete", "rtree_i32")]
    [InlineData("wal", "rtree_i32")]
    public void DefinitionAndRows_SurviveReopen(string journalMode, string module)
    {
        using (SatsaviConnection connection = Open(journalMode))
        {
            ExecAll(connection,
                $"CREATE VIRTUAL TABLE r USING {module}(id, x0, x1)",
                "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6), (3, 10, 12)",
                "UPDATE r SET x1 = 7 WHERE id = 2",
                "DELETE FROM r WHERE id = 3");
        }

        for (int reopen = 0; reopen < 2; reopen++)
        {
            using SatsaviConnection reopened = DbHelper.OpenFile(_path);
            Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT count(*) FROM r"));
            AssertRows(reopened, AllRows, "1|0.0|1.0", "2|5.0|7.0");
            AssertRows(reopened, "SELECT id FROM r WHERE x0 >= 2 AND x1 <= 8", "2");
            Assert.Equal($"CREATE VIRTUAL TABLE r USING {module}(id, x0, x1)",
                DbHelper.Scalar(reopened, "SELECT sql FROM satsavi_master WHERE name = 'r'"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void EveryOperationAfterReopen_MatchesSqlite(string journalMode)
    {
        string[][] sessions =
        {
            new[]
            {
                "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1, y0, y1)",
                "INSERT INTO r VALUES (1, 0, 1, 0, 1), (2, 5, 6, 5, 6), (9, 0.5, 2.5, -4, 8)",
                "INSERT INTO r(x0, x1) VALUES (3, 4)",
            },
            new[]
            {
                "INSERT INTO r VALUES (NULL, 7, 8, 7, 8)",
                "UPDATE r SET x0 = x0 - 1, y1 = 100 WHERE id = 2",
                "UPDATE r SET id = 30 WHERE id = 1",
            },
            new[]
            {
                "DELETE FROM r WHERE x0 > 6",
                "INSERT OR REPLACE INTO r VALUES (30, 40, 41, 40, 41)",
                "VACUUM",
            },
            new[] { "DELETE FROM r", "INSERT INTO r VALUES (NULL, 1, 2, 3, 4)" },
        };
        string[] queries =
        {
            "SELECT count(*) FROM r",
            "SELECT id, x0, x1, y0, y1 FROM r ORDER BY id",
            "SELECT id FROM r WHERE x0 >= 0 AND x1 <= 10 AND y0 >= -10 ORDER BY id",
            "PRAGMA integrity_check",
        };

        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        foreach (string[] session in sessions)
        {
            using (SatsaviConnection connection = Open(journalMode))
            {
                foreach (string sql in session)
                    Assert.Equal(SqliteScriptDifferential.RunSqlite(sqlite, sql), SqliteScriptDifferential.RunSatsavi(connection, sql));
                AssertSameAsSqlite(sqlite, connection, queries);
            }

            using SatsaviConnection reopened = DbHelper.OpenFile(_path);
            AssertSameAsSqlite(sqlite, reopened, queries);
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void SecondConnection_SeesCommittedChangesOnly(string journalMode)
    {
        using SatsaviConnection first = Open(journalMode);
        using SatsaviConnection second = DbHelper.OpenFile(_path);
        ExecAll(first, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)", "INSERT INTO r VALUES (1, 0, 1)");
        YieldWriter(first);
        AssertRows(second, AllRows, "1|0.0|1.0");

        ExecAll(second, "INSERT INTO r VALUES (2, 5, 6)", "UPDATE r SET x1 = 3 WHERE id = 1");
        YieldWriter(second);
        AssertRows(first, AllRows, "1|0.0|3.0", "2|5.0|6.0");

        if (journalMode == "wal")
        {
            ExecAll(first, "BEGIN", "INSERT INTO r VALUES (3, 7, 8)", "DELETE FROM r WHERE id = 1");
            AssertRows(second, AllRows, "1|0.0|3.0", "2|5.0|6.0");
            AssertRows(first, AllRows, "2|5.0|6.0", "3|7.0|8.0");
            DbHelper.Exec(first, "COMMIT");
            YieldWriter(first);
            AssertRows(second, AllRows, "2|5.0|6.0", "3|7.0|8.0");

            DbHelper.Exec(second, "BEGIN");
            AssertRows(second, AllRows, "2|5.0|6.0", "3|7.0|8.0");
            DbHelper.Exec(first, "DELETE FROM r WHERE id = 3");
            YieldWriter(first);
            AssertRows(second, AllRows, "2|5.0|6.0", "3|7.0|8.0");
            DbHelper.Exec(second, "COMMIT");
            AssertRows(second, AllRows, "2|5.0|6.0");
        }

        DbHelper.Exec(first, "DROP TABLE r");
        YieldWriter(first);
        Assert.Throws<SatsaviException>(() => DbHelper.Query(second, AllRows));
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM satsavi_master"));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void RollbackAndSavepoints_RestoreRowsLikeSqlite(string journalMode)
    {
        string[] script =
        {
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6)",
            "BEGIN",
            "INSERT INTO r VALUES (3, 8, 9)",
            "UPDATE r SET x1 = 50 WHERE id = 1",
            "DELETE FROM r WHERE id = 2",
            AllRows,
            "ROLLBACK",
            AllRows,
            "SELECT id FROM r WHERE x0 >= 4 AND x1 <= 7",
            "BEGIN",
            "INSERT INTO r VALUES (4, 1, 2)",
            "SAVEPOINT a",
            "DELETE FROM r",
            "INSERT INTO r VALUES (5, 1, 2)",
            "SAVEPOINT b",
            "INSERT INTO r VALUES (6, 1, 2)",
            "ROLLBACK TO b",
            AllRows,
            "ROLLBACK TO a",
            AllRows,
            "INSERT INTO r VALUES (NULL, 3, 4)",
            "RELEASE a",
            "COMMIT",
            AllRows,
            "SELECT count(*) FROM r",
            "PRAGMA integrity_check",
        };

        AssertTranscriptAndReopen(journalMode, script);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void FailedStatement_LeavesEarlierRowsOnly(string journalMode)
    {
        string[] script =
        {
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1)",
            "INSERT INTO r VALUES (2, 5, 6), (3, 7, 8), (1, 9, 9)",
            AllRows,
            "BEGIN",
            "INSERT INTO r VALUES (4, 5, 6)",
            "INSERT INTO r VALUES (5, 5, 6), (4, 7, 8)",
            AllRows,
            "INSERT INTO r VALUES (6, 1, 2)",
            "COMMIT",
            AllRows,
        };

        AssertTranscriptAndReopen(journalMode, script);
    }

    [Fact]
    public void RowsWrittenByATrigger_FollowTheOuterStatement()
    {
        string[] script =
        {
            "CREATE TABLE shape(id INTEGER PRIMARY KEY, a, b CHECK (b < 100))",
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "CREATE TRIGGER shape_ai AFTER INSERT ON shape BEGIN INSERT INTO r VALUES (NEW.id, NEW.a, NEW.b); END",
            "CREATE TRIGGER shape_ad AFTER DELETE ON shape BEGIN DELETE FROM r WHERE id = OLD.id; END",
            "INSERT INTO shape VALUES (1, 0, 1), (2, 5, 6)",
            "INSERT INTO shape VALUES (3, 7, 8), (4, 7, 500)",
            AllRows,
            "DELETE FROM shape WHERE id = 1",
            AllRows,
            "BEGIN",
            "INSERT INTO shape VALUES (7, 1, 2)",
            "ROLLBACK",
            AllRows,
        };

        AssertTranscriptAndReopen("wal", script);
    }

    [Fact]
    public void InMemoryDatabase_RollsRowsBack()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        ExecAll(connection,
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1)",
            "BEGIN",
            "INSERT INTO r VALUES (2, 0, 1)",
            "SAVEPOINT a",
            "DELETE FROM r",
            "ROLLBACK TO a");
        AssertRows(connection, AllRows, "1|0.0|1.0", "2|0.0|1.0");
        DbHelper.Exec(connection, "ROLLBACK");
        AssertRows(connection, AllRows, "1|0.0|1.0");
    }

    [Fact]
    public void Backup_CopiesRows()
    {
        string copy = Path.Combine(_tempDir, "copy.satsavi");
        using (SatsaviConnection connection = Open("wal"))
        {
            ExecAll(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)", "INSERT INTO r VALUES (1, 0, 1), (2, 3, 4)");
            connection.BackupDatabase(copy);
        }

        using SatsaviConnection restored = DbHelper.OpenFile(copy);
        AssertRows(restored, AllRows, "1|0.0|1.0", "2|3.0|4.0");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void RolledBackCreateAndDrop_RestoreTheCatalogAndRows(string journalMode)
    {
        using (SatsaviConnection connection = Open(journalMode))
        {
            ExecAll(connection, "BEGIN", "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)", "INSERT INTO r VALUES (1, 0, 1)", "ROLLBACK");
            SatsaviException missing = Assert.Throws<SatsaviException>(() => DbHelper.Query(connection, AllRows));
            Assert.Equal("no such table: r", missing.Message);
            Assert.Equal("0", DbHelper.Scalar(connection, "SELECT count(*) FROM satsavi_master"));

            ExecAll(connection,
                "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)", "INSERT INTO r VALUES (1, 0, 1)",
                "BEGIN", "DROP TABLE r", "ROLLBACK");
            AssertRows(connection, AllRows, "1|0.0|1.0");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertRows(reopened, AllRows, "1|0.0|1.0");
    }

    [Fact]
    public void DropTable_RemovesDefinitionAndRows()
    {
        using (SatsaviConnection connection = Open("delete"))
        {
            ExecAll(connection,
                "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
                "INSERT INTO r VALUES (1, 0, 1)",
                "DROP TABLE r");
            Assert.Equal("0", DbHelper.Scalar(connection, "SELECT count(*) FROM satsavi_master"));
            ExecAll(connection, "CREATE VIRTUAL TABLE r USING rtree(id, a, b)");
            Assert.Equal("0", DbHelper.Scalar(connection, "SELECT count(*) FROM r"));
            ExecAll(connection, "INSERT INTO r VALUES (7, 2, 3)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertRows(reopened, "SELECT id, a, b FROM r", "7|2.0|3.0");
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void DropTable_RemovesObjectsCreatedOnTheContentTable()
    {
        using (SatsaviConnection connection = Open("delete"))
        {
            ExecAll(connection,
                "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
                "CREATE TABLE log(a)",
                "CREATE INDEX stray_index ON r_rowid(c0)",
                "CREATE TRIGGER stray_trigger AFTER INSERT ON r_rowid BEGIN INSERT INTO log VALUES (1); END",
                "DROP TABLE r");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("log", DbHelper.Scalar(reopened, "SELECT group_concat(name) FROM satsavi_master"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void ExistingTableWithTheRowStoreName_RejectsTheCreateAndKeepsTheTable()
    {
        using SatsaviConnection connection = Open("delete");
        ExecAll(connection, "CREATE TABLE r_rowid(a)", "INSERT INTO r_rowid VALUES (1)");
        SatsaviException error = Assert.Throws<SatsaviException>(
            () => DbHelper.Exec(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)"));
        Assert.Equal("table \"r_rowid\" already exists", error.Message);
        Assert.Throws<SatsaviException>(() => DbHelper.Query(connection, AllRows));
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT a FROM r_rowid"));
    }

    [Fact]
    public void MissingRowStore_FailsInsteadOfLosingRows()
    {
        using (SatsaviConnection connection = Open("delete"))
        {
            ExecAll(connection,
                "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
                "INSERT INTO r VALUES (1, 0, 1)",
                "DROP TABLE r_rowid");
            AssertCorrupt(connection, "INSERT INTO r VALUES (2, 0, 1)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertCorrupt(reopened, "SELECT count(*) FROM r");
        DbHelper.Exec(reopened, "DROP TABLE r");
        Assert.Equal("0", DbHelper.Scalar(reopened, "SELECT count(*) FROM satsavi_master"));
    }

    [Fact]
    public void RowsStayInTheirOwnDatabase()
    {
        string otherPath = Path.Combine(_tempDir, "other.satsavi");
        using SatsaviConnection first = Open("delete");
        using SatsaviConnection second = DbHelper.OpenFile(otherPath);
        foreach (SatsaviConnection connection in new[] { first, second })
            DbHelper.Exec(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)");
        DbHelper.Exec(first, "INSERT INTO r VALUES (1, 0, 1)");
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM r"));
        DbHelper.Exec(second, "INSERT INTO r VALUES (2, 3, 4)");
        AssertRows(first, AllRows, "1|0.0|1.0");
        AssertRows(second, AllRows, "2|3.0|4.0");
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void RepeatedReadsAndRepeatedWrites_KeepTheLoadedIndex(string journalMode)
    {
        using (SatsaviConnection setup = Open(journalMode))
            ExecAll(setup, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)", "INSERT INTO r VALUES (1, 0, 1)");

        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, "INSERT INTO r VALUES (2, 2, 3)");
        object written = connection.Schema.FindTable("r")!.RTreeIndex!;
        for (int i = 3; i < 20; i++)
            DbHelper.Exec(connection, $"INSERT INTO r VALUES ({i}, {i}, {i + 1})");
        Assert.Same(written, connection.Schema.FindTable("r")!.RTreeIndex);

        Assert.Equal("19", DbHelper.Scalar(connection, "SELECT count(*) FROM r"));
        object read = connection.Schema.FindTable("r")!.RTreeIndex!;
        for (int i = 0; i < 5; i++)
            Assert.Equal("18", DbHelper.Scalar(connection, "SELECT count(*) FROM r WHERE x0 >= 2"));
        Assert.Same(read, connection.Schema.FindTable("r")!.RTreeIndex);
    }

    [Fact]
    public void RangeQueriesOverManyRows_AreTheSameBeforeAndAfterReopen()
    {
        const string insert =
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 4000) " +
            "INSERT INTO r SELECT i, i * 7 % 1000, i * 7 % 1000 + 3, i * 13 % 500, i * 13 % 500 + 2.5 FROM n";
        const string range = "SELECT id, x0, x1, y0, y1 FROM r WHERE x0 >= 100 AND x1 <= 400 AND y0 >= 50 AND y1 <= 300 ORDER BY id";
        List<string[]> before;
        using (SatsaviConnection connection = Open("wal"))
        {
            ExecAll(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1, y0, y1)", insert, "DELETE FROM r WHERE id % 5 = 0");
            before = DbHelper.Query(connection, range);
        }

        Assert.True(before.Count > 300);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal(before, DbHelper.Query(reopened, range));
        Assert.Equal("3200", DbHelper.Scalar(reopened, "SELECT count(*) FROM r"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    private SatsaviConnection Open(string journalMode)
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
        return connection;
    }

    private void AssertTranscriptAndReopen(string journalMode, string[] script)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        using (SatsaviConnection connection = Open(journalMode))
            AssertSameAsSqlite(sqlite, connection, script);

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertSameAsSqlite(sqlite, reopened, AllRows, "SELECT count(*) FROM r", "PRAGMA integrity_check");
    }

    private static void AssertSameAsSqlite(SqliteConnection sqlite, SatsaviConnection satsavi, params string[] statements)
    {
        foreach (string sql in statements)
        {
            Assert.Equal(
                $"{sql} => {SqliteScriptDifferential.RunSqlite(sqlite, sql)}",
                $"{sql} => {SqliteScriptDifferential.RunSatsavi(satsavi, sql)}");
        }
    }

    private static void AssertCorrupt(SatsaviConnection connection, string sql)
    {
        SatsaviException error = Assert.Throws<SatsaviException>(() => DbHelper.Query(connection, sql));
        Assert.Equal(ResultCode.Corrupt, error.ResultCode);
    }

    private static void AssertRows(SatsaviConnection connection, string sql, params string[] expected)
        => Assert.Equal(expected, DbHelper.Query(connection, sql).Select(static row => string.Join('|', row)));

    private static void ExecAll(SatsaviConnection connection, params string[] statements)
    {
        foreach (string sql in statements)
            DbHelper.Exec(connection, sql);
    }

    private static void YieldWriter(SatsaviConnection connection) => DbHelper.Scalar(connection, "SELECT 1");
}
