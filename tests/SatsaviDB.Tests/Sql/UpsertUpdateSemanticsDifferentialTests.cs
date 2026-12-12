using Xunit;

namespace SatsaviDB.Tests;

public sealed class UpsertUpdateSemanticsDifferentialTests
{
    [Fact]
    public void DoUpdate_EnforcesNotNullAndCheck()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT NOT NULL, n INT CHECK (n > 0))",
            "INSERT INTO t VALUES(1, 'a', 1), (2, 'b', 2)",
            "INSERT INTO t VALUES(1, 'x', 1) ON CONFLICT(id) DO UPDATE SET v = NULL",
            "INSERT INTO t VALUES(1, 'x', 1) ON CONFLICT(id) DO UPDATE SET n = -5",
            "INSERT INTO t VALUES(3, 'c', 3), (2, 'x', 1) ON CONFLICT(id) DO UPDATE SET n = 0",
            "INSERT INTO t SELECT id, v, n FROM t WHERE true ON CONFLICT DO UPDATE SET v = NULL",
            "INSERT INTO t VALUES(1, 'x', 9) ON CONFLICT(id) DO UPDATE SET v = excluded.v, n = excluded.n",
            "SELECT * FROM t ORDER BY id");
    }

    [Fact]
    public void DoUpdate_EnforcesStrictTypes()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE s(id INTEGER PRIMARY KEY, n INT) STRICT",
            "INSERT INTO s VALUES(1, 1)",
            "INSERT INTO s VALUES(1, 2) ON CONFLICT(id) DO UPDATE SET n = 'abc'",
            "INSERT INTO s VALUES(1, 2) ON CONFLICT(id) DO UPDATE SET n = '7'",
            "SELECT id, n, typeof(n) FROM s");
    }

    [Fact]
    public void DoUpdate_FiresUpdateTriggers()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v, w)",
            "CREATE TABLE log(n INTEGER PRIMARY KEY, e)",
            "CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO log(e) VALUES('bu ' || old.v || '>' || new.v); END",
            "CREATE TRIGGER au AFTER UPDATE ON t BEGIN INSERT INTO log(e) VALUES('au ' || old.v || '>' || new.v); END",
            "CREATE TRIGGER aw AFTER UPDATE OF w ON t BEGIN INSERT INTO log(e) VALUES('aw ' || new.w); END",
            "CREATE TRIGGER ai AFTER INSERT ON t BEGIN INSERT INTO log(e) VALUES('ai ' || new.v); END",
            "INSERT INTO t VALUES(1, 'a', 1)",
            "INSERT INTO t VALUES(1, 'b', 2), (2, 'c', 3) ON CONFLICT(id) DO UPDATE SET v = excluded.v",
            "INSERT INTO t VALUES(1, 'd', 4) ON CONFLICT(id) DO UPDATE SET w = excluded.w",
            "INSERT INTO t VALUES(1, 'e', 5) ON CONFLICT(id) DO UPDATE SET v = excluded.v WHERE excluded.w > 100",
            "SELECT e FROM log WHERE e NOT LIKE 'aw%' ORDER BY n",
            "SELECT e FROM log WHERE e LIKE 'aw%'",
            "SELECT * FROM t ORDER BY id");
    }

    [Fact]
    public void DoUpdate_TriggerCanRejectTheChange()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TRIGGER bu BEFORE UPDATE ON t WHEN new.v = 'no' BEGIN SELECT RAISE(ABORT, 'refused'); END",
            "INSERT INTO t VALUES(1, 'a')",
            "INSERT INTO t VALUES(5, 'q'), (1, 'no') ON CONFLICT(id) DO UPDATE SET v = excluded.v",
            "SELECT * FROM t ORDER BY id");
    }

    [Fact]
    public void BeforeInsertTriggers_FireForConflictingRows()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE log(n INTEGER PRIMARY KEY, e)",
            "CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO log(e) VALUES('bi ' || new.v); END",
            "INSERT INTO t VALUES(1, 'a')",
            "INSERT INTO t VALUES(1, 'b') ON CONFLICT(id) DO UPDATE SET v = excluded.v",
            "INSERT INTO t VALUES(1, 'c') ON CONFLICT(id) DO NOTHING",
            "INSERT OR IGNORE INTO t VALUES(1, 'd')",
            "INSERT INTO t VALUES(1, 'e')",
            "SELECT e FROM log ORDER BY n",
            "SELECT * FROM t");
    }

    [Fact]
    public void DoUpdate_EnforcesForeignKeys()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, k UNIQUE)",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, pk REFERENCES p(k) ON UPDATE CASCADE)",
            "CREATE TABLE r(id INTEGER PRIMARY KEY, pid REFERENCES p(id))",
            "INSERT INTO p VALUES(1, 'a'), (2, 'b')",
            "INSERT INTO c VALUES(1, 'a')",
            "INSERT INTO r VALUES(1, 2)",
            "INSERT INTO c VALUES(1, 'a') ON CONFLICT(id) DO UPDATE SET pk = 'missing'",
            "INSERT INTO p VALUES(1, 'z') ON CONFLICT(id) DO UPDATE SET k = excluded.k",
            "INSERT INTO p VALUES(2, 'b') ON CONFLICT(id) DO UPDATE SET id = 20",
            "SELECT * FROM p ORDER BY id",
            "SELECT * FROM c",
            "SELECT * FROM r");
    }

    [Fact]
    public void DoUpdate_MaintainsIndexesOfEveryKind()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, k UNIQUE, v, g AS (v * 2) STORED)",
            "CREATE INDEX t_v ON t(v)",
            "CREATE INDEX t_part ON t(v) WHERE v > 5",
            "CREATE INDEX t_expr ON t(v + 1)",
            "CREATE INDEX t_g ON t(g)",
            "INSERT INTO t(id, k, v) VALUES(1, 'a', 1), (2, 'b', 2), (3, 'c', 3)",
            "INSERT INTO t(id, k, v) VALUES(9, 'a', 10) ON CONFLICT(k) DO UPDATE SET v = excluded.v",
            "INSERT INTO t(id, k, v) VALUES(9, 'b', 7) ON CONFLICT(k) DO UPDATE SET v = excluded.v, id = 50",
            "INSERT INTO t(id, k, v) VALUES(3, 'q', 7) ON CONFLICT(id) DO UPDATE SET k = 'a'",
            "SELECT id, k, v, g FROM t ORDER BY id",
            "SELECT id FROM t WHERE v = 10",
            "SELECT id FROM t WHERE v > 5 ORDER BY v",
            "SELECT id FROM t WHERE v + 1 = 8",
            "SELECT id FROM t WHERE g = 20",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void DoUpdate_ReturningChangesAndLastRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, k UNIQUE, v)",
            "INSERT INTO t VALUES(1, 'a', 1), (7, 'b', 2)",
            "INSERT INTO t(k, v) VALUES('a', 10), ('c', 30), ('b', 20) ON CONFLICT(k) DO UPDATE SET v = v + excluded.v RETURNING id, k, v",
            "SELECT changes(), last_insert_rowid()",
            "INSERT INTO t VALUES(1, 'x', 0) ON CONFLICT(id) DO UPDATE SET id = 100 RETURNING id, k",
            "SELECT changes()",
            "SELECT * FROM t ORDER BY id");
    }

    [Theory]
    [InlineData("CREATE TABLE t(v)")]
    [InlineData("CREATE TABLE t(id INTEGER PRIMARY KEY, v)")]
    public void BeforeInsertTrigger_InsertingIntoTheSameTable_KeepsBothRows(string createTable)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            createTable,
            "CREATE TRIGGER bi BEFORE INSERT ON t WHEN new.v = 'x' BEGIN INSERT INTO t(v) VALUES('from trigger'); END",
            "INSERT INTO t(v) VALUES('a')",
            "INSERT INTO t(v) VALUES('x')",
            "SELECT rowid, v FROM t ORDER BY rowid",
            "PRAGMA integrity_check");
    }
}
