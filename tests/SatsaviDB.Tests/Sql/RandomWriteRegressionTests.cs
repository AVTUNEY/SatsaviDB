using Xunit;

namespace SatsaviDB.Tests;

public sealed class RandomWriteRegressionTests
{
    private static void Same(params string[] statements) => SqliteScriptDifferential.AssertSameTranscript(statements);

    [Fact]
    public void ForeignKeys_AreCheckedWhenTheStatementEnds()
        => Same(
            "PRAGMA foreign_keys = 1",
            "CREATE TABLE node(id INTEGER PRIMARY KEY, parent REFERENCES node(id))",
            "INSERT INTO node VALUES (1, 2), (2, NULL), (3, 1)",
            "INSERT INTO node VALUES (4, 9), (5, NULL)",
            "DELETE FROM node WHERE id IN (1, 2)",
            "DELETE FROM node",
            "SELECT * FROM node",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, k UNIQUE, v)",
            "CREATE TABLE c(k REFERENCES p(k))",
            "INSERT INTO p VALUES (1, x'61', 1), (2, 5, 1), (3, 'q', 1)",
            "INSERT INTO c VALUES (x'61'), (0.5)",
            "INSERT INTO c VALUES (x'61')",
            "DELETE FROM p WHERE v = 1",
            "SELECT id FROM p ORDER BY id",
            "INSERT OR FAIL INTO c VALUES ('q'), ('missing'), ('q')",
            "SELECT count(*) FROM c");

    [Fact]
    public void DeferredForeignKeys_AreForgottenWhenTheStatementFails()
        => Same(
            "PRAGMA foreign_keys = 0",
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, pid REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED, a, b, UNIQUE (a, b))",
            "INSERT INTO c VALUES (0, 9, 3, 3)",
            "PRAGMA foreign_keys = 1",
            "INSERT INTO c VALUES (5, 7, '', 7), (8, 7, '', 7)",
            "PRAGMA integrity_check",
            "SELECT id FROM c WHERE a = 3",
            "BEGIN", "INSERT INTO c VALUES (6, 20, 1, 1)", "COMMIT", "INSERT INTO p VALUES (20)", "COMMIT",
            "BEGIN", "SAVEPOINT s", "INSERT INTO c VALUES (7, 30, 2, 2)", "ROLLBACK TO s", "COMMIT",
            "SELECT id, pid FROM c ORDER BY id", "PRAGMA foreign_key_check");

    [Fact]
    public void ForeignKeyCheck_ReportsRowsWithoutAParentTable()
        => Same(
            "PRAGMA foreign_keys = 0",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, a REFERENCES missing(x))",
            "INSERT INTO c VALUES (1, 5), (2, NULL), (3, 'x')",
            "PRAGMA foreign_key_check");

    [Fact]
    public void WithoutRowidTables_RejectNullKeysAndKeepLastInsertRowid()
        => Same(
            "CREATE TABLE r(a)", "INSERT INTO r(rowid, a) VALUES (42, 1)",
            "CREATE TABLE w(x INTEGER, y TEXT, z, PRIMARY KEY (x, y)) WITHOUT ROWID",
            "INSERT INTO w(x) VALUES (1)", "INSERT OR IGNORE INTO w(x, y) VALUES (1, NULL), (2, 'b')",
            "SELECT x, y, last_insert_rowid(), changes() FROM w");

    [Fact]
    public void IndexesOnVirtualGeneratedColumns_HoldTheComputedValues()
        => Same(
            "CREATE TABLE g(m INTEGER, n TEXT, q AS (m * 2) VIRTUAL, r AS (n || '!') VIRTUAL)",
            "INSERT INTO g(m, n) VALUES (1, 'a'), (2, 'b')",
            "CREATE INDEX gq ON g(q, r)", "PRAGMA integrity_check", "SELECT n FROM g WHERE q = 4", "REINDEX", "PRAGMA integrity_check",
            "SELECT n FROM g WHERE q = 2 AND r = 'a!'");

    [Fact]
    public void DeleteTriggersThatChangeTheRow_LeaveNoStaleIndexEntries()
    {
        using var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE g(id INTEGER PRIMARY KEY, m INTEGER, n TEXT)", "CREATE INDEX gn ON g(m, n)",
            "CREATE TRIGGER t BEFORE DELETE ON g BEGIN UPDATE g SET n = n + 1 WHERE n = old.n; END",
            "INSERT INTO g VALUES (1, 2, 8), (2, 2, 9)", "DELETE FROM g WHERE m = 2");
        db.AssertIntegrityOk();
    }

    [Fact]
    public void TriggerRowValues_AreComparedWithoutColumnAffinity()
        => Same(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT)", "CREATE TABLE log(e)",
            "CREATE TRIGGER a AFTER INSERT ON t WHEN new.s > 6 BEGIN INSERT INTO log VALUES ('when ' || new.s); END",
            "CREATE TRIGGER b AFTER DELETE ON t BEGIN INSERT INTO log SELECT 'equal' WHERE old.s = 3; INSERT INTO log SELECT 'id' WHERE old.id = '1'; END",
            "INSERT INTO t VALUES (1, '3')", "DELETE FROM t", "SELECT e FROM log");

    [Fact]
    public void ConflictClauses_ApplyInsideTriggers()
        => Same(
            "CREATE TABLE t(a)", "CREATE TABLE u(x UNIQUE, y)", "INSERT INTO u VALUES (1, 'old')",
            "CREATE TRIGGER r AFTER INSERT ON t BEGIN INSERT INTO u VALUES (new.a, 'new'); END",
            "INSERT INTO t VALUES (1)", "INSERT OR IGNORE INTO t VALUES (1)", "SELECT * FROM u", "INSERT OR REPLACE INTO t VALUES (1)", "SELECT * FROM u");

    [Fact]
    public void AutoincrementValuesOfSkippedRows_AreNotReused()
        => Same(
            "CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, k NOT NULL)",
            "INSERT OR IGNORE INTO t(k) VALUES (NULL), ('a'), (NULL)", "INSERT INTO t(k) VALUES ('b')", "SELECT * FROM t");

    [Fact]
    public void UpsertTargets_AreCheckedBeforeOtherConstraints()
        => Same(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, k UNIQUE, v)", "INSERT INTO p VALUES (0, 4, 'old')",
            "INSERT INTO p VALUES (0, 4, 'x') ON CONFLICT (k) DO NOTHING",
            "INSERT INTO p VALUES (0, 4, 'x') ON CONFLICT (k) DO UPDATE SET v = excluded.v", "SELECT * FROM p");

    [Fact]
    public void UpdateFrom_ReadsJoinsSubqueriesViewsAndValues()
        => Same(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a)", "CREATE TABLE a(x, y)", "CREATE TABLE b(y, z)", "CREATE VIEW v AS SELECT x, y * 2 AS d FROM a",
            "INSERT INTO a VALUES (1, 10), (2, 20)", "INSERT INTO b VALUES (10, 'p'), (99, 'q')", "INSERT INTO t VALUES (1, 0), (2, 0), (3, 0)",
            "UPDATE t SET a = b.z FROM a JOIN b ON b.y = a.y WHERE a.x = t.id", "SELECT * FROM t",
            "UPDATE t SET a = ifnull(b.z, 'none') FROM a LEFT JOIN b ON b.y = a.y WHERE a.x = t.id", "SELECT * FROM t",
            "UPDATE t SET a = d FROM v WHERE x = t.id", "SELECT * FROM t", "UPDATE t SET a = b.z FROM a JOIN b USING (y) WHERE a.x = t.id", "SELECT * FROM t",
            "UPDATE t SET a = f.y FROM (SELECT * FROM a WHERE y > 10) f WHERE f.x = id", "SELECT * FROM t",
            "UPDATE t SET a = c.column2 FROM (VALUES (1, 5), (3, 6)) c WHERE c.column1 = t.id", "SELECT * FROM t",
            "WITH k AS (SELECT x + 1 AS x FROM a) UPDATE t SET a = p.x + q.x FROM k p JOIN k q ON p.x < q.x WHERE t.id = 1", "SELECT * FROM t");

    [Fact]
    public void WritesThroughViews_CompareWithTheColumnTypes()
        => Same(
            "CREATE TABLE c(id INTEGER PRIMARY KEY, a)", "INSERT INTO c VALUES (2, 'x'), (3, 'y')", "CREATE VIEW v AS SELECT id AS cid, a FROM c",
            "CREATE TRIGGER vd INSTEAD OF DELETE ON v BEGIN DELETE FROM c WHERE id = old.cid; END",
            "CREATE TRIGGER vu INSTEAD OF UPDATE ON v BEGIN UPDATE c SET a = new.a WHERE id = old.cid; END",
            "UPDATE v SET a = 'z' WHERE cid = '3'", "DELETE FROM v WHERE cid = '2.0'", "SELECT * FROM c",
            "UPDATE v SET a = 1 WHERE cid IN (SELECT missing FROM c)");

    [Fact]
    public void VacuumInsideATransaction_FailsAndRollbackRestoresIndexes()
        => Same(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, k UNIQUE)", "CREATE TABLE w(x NOT NULL, y, PRIMARY KEY (x, y)) WITHOUT ROWID",
            "BEGIN", "INSERT INTO p VALUES (8, 4)", "VACUUM", "INSERT OR ROLLBACK INTO w VALUES (NULL, 1)",
            "PRAGMA integrity_check", "SELECT count(*) FROM p WHERE k = 4");

    [Fact]
    public void Analyze_KeepsTheChangeCounters()
        => Same("CREATE TABLE t(a)", "INSERT INTO t VALUES (1), (2), (3)", "ANALYZE", "SELECT changes(), total_changes(), last_insert_rowid()");

    [Fact]
    public void CreateTableIfNotExists_IgnoresTheQueryWhenTheTableExists()
        => Same("CREATE TABLE t(a)", "CREATE TABLE IF NOT EXISTS t AS SELECT missing FROM t", "SELECT * FROM t");

    [Fact]
    public void RowidInJoins_IsTheKeyOfItsTable()
        => Same(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, k)", "CREATE TABLE c(id INTEGER PRIMARY KEY, pid INTEGER, z)", "CREATE TABLE n(pid INTEGER, v)",
            "CREATE INDEX ci ON c(pid)", "CREATE INDEX ni ON n(pid)", "INSERT INTO p VALUES (1, 0)", "INSERT INTO c VALUES (5, 1, 9), (6, 1, 8)", "INSERT INTO n VALUES (1, '2'), (1, '1')",
            "SELECT c.rowid FROM p JOIN c ON c.pid = p.id ORDER BY 1", "SELECT n.rowid FROM p JOIN n ON n.pid = p.id ORDER BY 1", "SELECT n._rowid_, c.oid FROM n JOIN c ON c.pid = n.pid ORDER BY 1, 2",
            "SELECT id FROM c WHERE rowid = '5'", "SELECT v FROM n WHERE rowid >= '2'", "SELECT x.v FROM n x JOIN n y ON y.v = x.rowid ORDER BY 1", "SELECT id FROM c WHERE c.rowid IS NULL OR c.rowid IN ('6', 7)");

    [Fact]
    public void IndexesWithACommonPrefix_AnswerTheSameQueries()
        => Same(
            "CREATE TABLE w(x INTEGER, y TEXT, z, PRIMARY KEY (x, y))", "CREATE INDEX wx ON w(x)", "INSERT INTO w VALUES (4, 'a', 1), (4, 'b', 2)",
            "SELECT z FROM w WHERE y = 'a' AND x = 4", "SELECT z FROM w WHERE (y = 'b' AND z = 2) AND x = 4", "SELECT x FROM w WHERE x = 4 AND y = 'b'");
}
