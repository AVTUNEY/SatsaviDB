using Xunit;

namespace SatsaviDB.Tests;

public sealed class ReplaceAndBeforeUpdateDifferentialTests
{
    private static string[] ReplaceScript(string onDelete, string recursiveTriggers) =>
    [
        "PRAGMA foreign_keys = ON",
        $"PRAGMA recursive_triggers = {recursiveTriggers}",
        "CREATE TABLE p(id INTEGER PRIMARY KEY, u UNIQUE, v)",
        "CREATE TABLE log(n INTEGER PRIMARY KEY, e)",
        $"CREATE TABLE c(k INTEGER PRIMARY KEY, pid DEFAULT 9 REFERENCES p(id) ON DELETE {onDelete})",
        "CREATE TRIGGER bd BEFORE DELETE ON p BEGIN INSERT INTO log(e) VALUES('bd ' || old.id); END",
        "CREATE TRIGGER ad AFTER DELETE ON p BEGIN INSERT INTO log(e) VALUES('ad ' || old.id); END",
        "INSERT INTO p VALUES(1, 'a', 0), (2, 'b', 0), (3, 'c', 0), (9, 'z', 0)",
        "INSERT INTO c VALUES(1, 1), (2, 2), (3, 2), (4, 3)",
        "INSERT OR REPLACE INTO p VALUES(1, 'a2', 1)",
        "SELECT changes()",
        "SELECT * FROM c ORDER BY k",
        "REPLACE INTO p VALUES(20, 'b', 1)",
        "SELECT * FROM c ORDER BY k",
        "REPLACE INTO p VALUES(1, 'c', 2)",
        "UPDATE OR REPLACE p SET id = 2 WHERE id = 1",
        "UPDATE OR REPLACE p SET u = 'z' WHERE id = 3",
        "SELECT * FROM p ORDER BY id",
        "SELECT * FROM c ORDER BY k",
        "SELECT e FROM log ORDER BY n",
        "PRAGMA foreign_key_check",
        "PRAGMA integrity_check",
    ];

    [Theory]
    [InlineData("CASCADE", "OFF")]
    [InlineData("CASCADE", "ON")]
    [InlineData("SET NULL", "OFF")]
    [InlineData("SET DEFAULT", "OFF")]
    [InlineData("RESTRICT", "OFF")]
    [InlineData("NO ACTION", "OFF")]
    [InlineData("NO ACTION", "ON")]
    public void Replace_RunsForeignKeyActionsAndTriggersForDeletedRows(string onDelete, string recursiveTriggers)
        => SqliteScriptDifferential.AssertSameTranscript(ReplaceScript(onDelete, recursiveTriggers));

    [Fact]
    public void Replace_OfSelfReferencingRows()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE n(id INTEGER PRIMARY KEY, parent REFERENCES n(id) ON DELETE CASCADE, v UNIQUE)",
            "INSERT INTO n VALUES(1, NULL, 'a'), (2, 1, 'b'), (3, 2, 'c'), (4, NULL, 'd')",
            "REPLACE INTO n VALUES(1, NULL, 'a2')",
            "SELECT * FROM n ORDER BY id",
            "REPLACE INTO n VALUES(5, 1, 'd')",
            "SELECT * FROM n ORDER BY id",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void BeforeUpdateTrigger_ChangesToOtherColumnsAreKept()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b, c, g AS (b || c) STORED)",
            "CREATE INDEX t_a ON t(a)",
            "CREATE INDEX t_ab ON t(a, b)",
            "CREATE INDEX t_b ON t(b)",
            "CREATE INDEX t_g ON t(g)",
            "CREATE TABLE log(e)",
            "INSERT INTO t(id, a, b, c) VALUES(1, 1, 1, 1), (2, 2, 2, 2)",
            "CREATE TRIGGER bu BEFORE UPDATE OF a ON t BEGIN UPDATE t SET b = 'trig' WHERE id = old.id; END",
            "CREATE TRIGGER au AFTER UPDATE OF a ON t BEGIN INSERT INTO log VALUES(old.b || '>' || new.b); END",
            "UPDATE t SET a = a + 10",
            "SELECT * FROM t ORDER BY id",
            "UPDATE t SET a = 50, c = 'x' WHERE id = 2",
            "INSERT INTO t(id, a) VALUES(1, 99) ON CONFLICT(id) DO UPDATE SET a = excluded.a",
            "SELECT * FROM t ORDER BY id",
            "SELECT * FROM log",
            "SELECT id FROM t WHERE b = 'trig' ORDER BY id",
            "SELECT id FROM t WHERE a = 50 AND b = 'trig'",
            "SELECT id FROM t WHERE g = 'trigx'",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void Upsert_TargetMustMatchAUniqueConstraint()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b, c, d UNIQUE)",
            "CREATE INDEX t_b ON t(b)",
            "CREATE UNIQUE INDEX t_bc ON t(b, c)",
            "CREATE UNIQUE INDEX t_part ON t(c) WHERE b = 1",
            "INSERT INTO t VALUES(1, 1, 1, 1) ON CONFLICT(b) DO NOTHING",
            "INSERT INTO t VALUES(1, 1, 1, 1) ON CONFLICT(c) DO UPDATE SET b = 2",
            "INSERT INTO t VALUES(1, 1, 1, 1) ON CONFLICT(a, d) DO NOTHING",
            "INSERT INTO t VALUES(1, 1, 1, 1) ON CONFLICT(c, b) DO NOTHING",
            "INSERT INTO t VALUES(2, 1, 1, 2) ON CONFLICT(c, b) DO UPDATE SET d = 'hit'",
            "INSERT INTO t VALUES(3, 1, 1, 3) ON CONFLICT(c) WHERE b = 1 DO UPDATE SET d = 'part'",
            "INSERT INTO t VALUES(3, 1, 1, 3) ON CONFLICT(nosuch) DO NOTHING",
            "SELECT * FROM t");
    }

    [Fact]
    public void NullInEmptyList_IsFalse()
        => SqliteScriptDifferential.AssertSameTranscript(
            "SELECT NULL IN (), NULL NOT IN (), 1 IN (), 1 NOT IN ()");
}

public sealed class NestedWritesDuringScanDifferentialTests
{
    private const string Fill =
        "WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 300) INSERT INTO t SELECT n, n % 7, n, 'row ' || n FROM s";

    private const string Grow = "UPDATE t SET pad = pad || substr('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', 1, 20 + old.id % 25) WHERE id IN (old.id, old.id + 1, old.id + 40)";

    [Theory]
    [InlineData("UPDATE t SET v = v + 1000")]
    [InlineData("UPDATE t SET v = v + 1000 WHERE id BETWEEN 50 AND 200")]
    [InlineData("UPDATE t SET v = v + 1000 WHERE k = 3")]
    [InlineData("UPDATE t SET v = v + 1000 WHERE v % 2 = 0")]
    [InlineData("DELETE FROM t WHERE id % 3 = 0")]
    [InlineData("DELETE FROM t WHERE k = 2")]
    [InlineData("DELETE FROM t")]
    public void TriggersRewritingTheScannedTable_VisitEveryRow(string statement)
    {
        foreach (string timing in new[] { "BEFORE", "AFTER" })
        {
            SqliteScriptDifferential.AssertSameTranscript(
                "CREATE TABLE t(id INTEGER PRIMARY KEY, k, v, pad)",
                "CREATE INDEX t_k ON t(k)",
                "CREATE INDEX t_kv ON t(k, v)",
                Fill,
                $"CREATE TRIGGER tu {timing} UPDATE OF v ON t BEGIN {Grow}; END",
                $"CREATE TRIGGER td {timing} DELETE ON t BEGIN {Grow}; DELETE FROM t WHERE id = old.id + 5 AND old.id % 2 = 0; END",
                statement,
                "SELECT count(*), sum(v), sum(length(pad)), min(id), max(id) FROM t",
                "SELECT * FROM t ORDER BY id",
                "SELECT id FROM t WHERE k = 3 ORDER BY id",
                "PRAGMA integrity_check");
        }
    }

    [Fact]
    public void CascadesIntoTheScannedTable_VisitEveryRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE n(id INTEGER PRIMARY KEY, key UNIQUE, parent REFERENCES n(key) ON UPDATE CASCADE ON DELETE CASCADE, pad)",
            "WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 200) INSERT INTO n SELECT i, 'k' || i, CASE WHEN i > 10 THEN 'k' || (i / 2) END, 'p' FROM s",
            "UPDATE n SET key = key || '-a much longer key than before'",
            "SELECT * FROM n ORDER BY id",
            "PRAGMA foreign_key_check",
            "DELETE FROM n WHERE id % 5 = 0",
            "SELECT * FROM n ORDER BY id",
            "PRAGMA foreign_key_check",
            "PRAGMA integrity_check");
    }
}
