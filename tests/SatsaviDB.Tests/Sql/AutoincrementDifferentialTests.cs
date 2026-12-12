using System.IO;
using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class AutoincrementDifferentialTests
{
    private static void AssertSameWithSequenceTable(SqliteDifferentialHarness harness, params string[] statements)
    {
        var expected = new StringBuilder();
        var actual = new StringBuilder();
        foreach (string sql in statements)
        {
            expected.Append(sql).Append(" => ")
                .AppendLine(SqliteScriptDifferential.RunSqlite(harness.Sqlite, sql.Replace("SEQUENCE", "sqlite_sequence")));
            actual.Append(sql).Append(" => ")
                .AppendLine(SqliteScriptDifferential.RunSatsavi(harness.Satsavi, sql.Replace("SEQUENCE", "satsavi_sequence")));
        }

        Assert.Equal(expected.ToString(), actual.ToString(), ignoreCase: true);
    }

    [Fact]
    public void AutoincrementNeverReusesRowids()
    {
        using var harness = new SqliteDifferentialHarness();
        AssertSameWithSequenceTable(harness,
            "CREATE TABLE a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "SELECT name, seq FROM SEQUENCE",
            "INSERT INTO a(v) VALUES('x'), ('y'), ('z')",
            "DELETE FROM a WHERE id = 3",
            "INSERT INTO a(v) VALUES('w')",
            "INSERT INTO a VALUES(10, 'ten')",
            "DELETE FROM a WHERE id = 10",
            "INSERT INTO a VALUES(NULL, 'eleven'), (5, 'five')",
            "INSERT INTO a(v) SELECT 'twelve'",
            "SELECT * FROM a ORDER BY id",
            "SELECT name, seq FROM SEQUENCE ORDER BY name",
            "BEGIN",
            "INSERT INTO a(v) VALUES('rolled back')",
            "ROLLBACK",
            "INSERT INTO a(v) VALUES('after rollback')",
            "INSERT INTO a VALUES(13, 'dup'), (13, 'dup')",
            "SELECT name, seq FROM SEQUENCE ORDER BY name",
            "CREATE TABLE b(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO b(v) SELECT v FROM a",
            "ALTER TABLE b RENAME TO b2",
            "DROP TABLE a",
            "SELECT name, seq FROM SEQUENCE ORDER BY name",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void AutoincrementOnlyOnIntegerPrimaryKey()
    {
        using var harness = new SqliteDifferentialHarness();
        SqliteScriptDifferential.AssertSameTranscriptOn(harness,
            "CREATE TABLE d(id TEXT PRIMARY KEY AUTOINCREMENT)",
            "CREATE TABLE f(id INTEGER PRIMARY KEY AUTOINCREMENT, v) WITHOUT ROWID");
        Assert.Contains("syntax error", SqliteScriptDifferential.RunSqlite(harness.Sqlite, "CREATE TABLE e(id INTEGER AUTOINCREMENT)"));
        Assert.Contains("syntax error", SqliteScriptDifferential.RunSatsavi(harness.Satsavi, "CREATE TABLE e(id INTEGER AUTOINCREMENT)"));
    }

    [Fact]
    public void SequenceSurvivesReopenAndOldFilesStillOpen()
    {
        var (connection, directory) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(directory, "test.satsavi");
            DbHelper.Exec(connection, "CREATE TABLE plain(id INTEGER PRIMARY KEY, v)");
            DbHelper.Exec(connection, "INSERT INTO plain(v) VALUES('a')");
            Assert.Empty(DbHelper.Column(connection, "SELECT name FROM satsavi_master WHERE name = 'satsavi_sequence'"));
            connection.Dispose();

            using (var reopened = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(reopened, "CREATE TABLE a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)");
                DbHelper.Exec(reopened, "INSERT INTO a(v) VALUES('x'), ('y')");
                DbHelper.Exec(reopened, "DELETE FROM a WHERE id = 2");
                Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "DROP TABLE satsavi_sequence"));
            }

            using var again = DbHelper.OpenFile(path);
            DbHelper.Exec(again, "INSERT INTO a(v) VALUES('z')");
            Assert.Equal(new[] { "1", "3" }, DbHelper.Column(again, "SELECT id FROM a ORDER BY id").ToArray());
            Assert.Equal("3", DbHelper.Scalar(again, "SELECT seq FROM satsavi_sequence WHERE name = 'a'"));
            Assert.Equal("ok", DbHelper.Scalar(again, "PRAGMA integrity_check"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ExhaustedSequence_FailsWithDatabaseFull()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO a VALUES(9223372036854775806, 'm1')",
            "INSERT INTO a(v) VALUES('m')",
            "INSERT INTO a(v) VALUES('over')",
            "INSERT INTO a(v) VALUES('x'), ('y')",
            "INSERT INTO a VALUES(NULL, 'null key')",
            "SELECT * FROM a ORDER BY id",
            "DELETE FROM a",
            "INSERT INTO a(v) VALUES('after delete')",
            "INSERT INTO a VALUES(5, 'explicit')",
            "SELECT * FROM a ORDER BY id");
    }
}
