using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ChangeCounterDifferentialTests
{
    private const string Counters = "SELECT changes(), total_changes(), last_insert_rowid()";

    [Fact]
    public void ChangesCountRowsOfLastDmlStatementOnly()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT UNIQUE, b INT)",
            "CREATE INDEX tb ON t(b)",
            Counters,
            "INSERT INTO t(a, b) VALUES ('x', 1), ('y', 2), ('z', 3)",
            Counters,
            "CREATE TABLE z(q)",
            Counters,
            "SELECT * FROM t",
            Counters,
            "UPDATE t SET b = b + 1 WHERE id < 3",
            Counters,
            "UPDATE t SET b = b WHERE id = 3",
            Counters,
            "DELETE FROM t WHERE id > 100",
            Counters,
            "DELETE FROM t WHERE id = 3",
            Counters,
            "BEGIN",
            "DELETE FROM t",
            Counters,
            "ROLLBACK",
            Counters);
    }

    [Fact]
    public void ConflictResolutionAndUpsertCountLikeSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT UNIQUE, b INT)",
            "INSERT INTO t(a, b) VALUES ('x', 1), ('y', 2)",
            "INSERT OR REPLACE INTO t(id, a, b) VALUES (10, 'x', 7)",
            Counters,
            "INSERT INTO t(a, b) VALUES ('y', 0) ON CONFLICT(a) DO UPDATE SET b = 99",
            Counters,
            "INSERT INTO t(a, b) VALUES ('y', 0) ON CONFLICT(a) DO NOTHING",
            Counters,
            "INSERT INTO t(a, b) VALUES ('y', 5)",
            "SELECT changes(), total_changes()",
            "INSERT OR FAIL INTO t(a, b) VALUES ('n1', 1), ('x', 1)",
            "SELECT changes(), total_changes()",
            "CREATE TABLE f(x)",
            "INSERT INTO f SELECT b FROM t",
            Counters,
            "CREATE TABLE copy AS SELECT * FROM t",
            Counters);
    }

    [Fact]
    public void TriggerChangesCountInTotalOnly()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT)",
            "CREATE TABLE log(m)",
            "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.a); INSERT INTO log VALUES (new.id); END",
            "INSERT INTO t(a) VALUES ('r'), ('s')",
            Counters,
            "DELETE FROM log",
            Counters,
            "CREATE VIEW v AS SELECT a FROM t",
            "CREATE TRIGGER vt INSTEAD OF INSERT ON v BEGIN INSERT INTO log VALUES (new.a); END",
            "INSERT INTO v VALUES ('k'), ('l')",
            Counters,
            "SELECT count(*) FROM log");
    }

    [Fact]
    public void ExecuteNonQueryReturnsRowsChangedByTheStatement()
    {
        using var harness = new SqliteDifferentialHarness();
        string[] statements =
        [
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT UNIQUE)",
            "CREATE INDEX ta ON t(a)",
            "INSERT INTO t(a) VALUES ('x'), ('y'), ('z')",
            "UPDATE t SET a = a || '1' WHERE id > 1",
            "INSERT OR REPLACE INTO t(id, a) VALUES (1, 'y1')",
            "DELETE FROM t",
        ];
        int[] expected = [0, 0, 3, 2, 1, 2];
        for (int i = 0; i < statements.Length; i++)
        {
            using SqliteCommand command = harness.Sqlite.CreateCommand();
            command.CommandText = statements[i];
            int sqlite = command.ExecuteNonQuery();
            int satsavi = harness.Satsavi.ExecuteNonQuery(statements[i]);
            Assert.Equal(expected[i], satsavi);
            if (i >= 2)
                Assert.Equal(sqlite, satsavi);
        }

        Assert.Equal(2, harness.Satsavi.Changes);
        Assert.Equal(8, harness.Satsavi.TotalChanges);
        Assert.Equal(0, harness.Satsavi.ExecuteNonQuery("CREATE TABLE later(x)"));
        Assert.Equal(2, harness.Satsavi.Changes);
    }
}
