using Xunit;

namespace SatsaviDB.Tests;

public sealed class ForeignKeyDifferentialTests
{
    private static readonly string[] Schema =
    {
        "CREATE TABLE p(id INTEGER PRIMARY KEY, code TEXT UNIQUE, v)",
        "CREATE TABLE c1(pid REFERENCES p ON DELETE CASCADE ON UPDATE CASCADE, tag)",
        "CREATE TABLE c2(pcode REFERENCES p(code) ON DELETE SET NULL ON UPDATE CASCADE, tag)",
        "CREATE TABLE c3(pid INTEGER DEFAULT 1 REFERENCES p(id) ON DELETE SET DEFAULT, tag)",
        "CREATE TABLE c4(pid REFERENCES p(id) ON DELETE RESTRICT ON UPDATE RESTRICT, tag)",
        "CREATE TABLE c5(pcode REFERENCES p(code), tag)",
    };

    [Fact]
    public void ForeignKeysAreOffByDefault()
    {
        using var harness = new SqliteDifferentialHarness();
        Assert.Equal("[(0)]", SqliteScriptDifferential.RunSatsavi(harness.Satsavi, "PRAGMA foreign_keys"));
        SqliteScriptDifferential.RunSqlite(harness.Sqlite, "PRAGMA foreign_keys = OFF");
        var script = new System.Collections.Generic.List<string>(Schema)
        {
            "PRAGMA foreign_keys",
            "INSERT INTO c1 VALUES(99, 'orphan')",
            "INSERT INTO p VALUES(1, 'a', 'one')",
            "INSERT INTO c1 VALUES(1, 'child')",
            "DELETE FROM p",
            "SELECT * FROM c1 ORDER BY tag",
            "PRAGMA foreign_key_check",
        };
        SqliteScriptDifferential.AssertSameTranscriptOn(harness, script.ToArray());
    }

    [Fact]
    public void IntegrityCheck_DoesNotReportForeignKeyViolations()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = OFF",
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE c(x REFERENCES p(id))",
            "INSERT INTO c VALUES(5)",
            "PRAGMA integrity_check",
            "PRAGMA quick_check",
            "PRAGMA foreign_key_check",
            "PRAGMA foreign_keys = ON",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void ParentDeleteAndUpdate_RunTheDeclaredActions()
    {
        var script = new System.Collections.Generic.List<string>(Schema)
        {
            "PRAGMA foreign_keys = ON",
            "PRAGMA foreign_keys",
            "INSERT INTO p VALUES(1, 'a', 'one'), (2, 'b', 'two'), (3, 'c', 'three'), (4, 'd', 'four'), (5, 'e', 'five')",
            "INSERT INTO c1 VALUES(2, 'c1-2'), (3, 'c1-3')",
            "INSERT INTO c2 VALUES('b', 'c2-b'), ('c', 'c2-c')",
            "INSERT INTO c3 VALUES(3, 'c3-3')",
            "INSERT INTO c4 VALUES(4, 'c4-4')",
            "INSERT INTO c5 VALUES('e', 'c5-e'), (NULL, 'c5-null')",
            "DELETE FROM p WHERE id = 2",
            "DELETE FROM p WHERE id = 3",
            "SELECT * FROM c1 ORDER BY tag",
            "SELECT * FROM c2 ORDER BY tag",
            "SELECT * FROM c3 ORDER BY tag",
            "DELETE FROM p WHERE id = 4",
            "DELETE FROM p WHERE v = 'five'",
            "UPDATE p SET id = 40 WHERE id = 4",
            "UPDATE p SET code = 'aa' WHERE id = 1",
            "INSERT INTO c2 VALUES('aa', 'c2-aa')",
            "INSERT INTO c1 VALUES(1, 'c1-1')",
            "UPDATE p SET code = 'a2' WHERE id = 1",
            "UPDATE p SET code = 'e2' WHERE id = 5",
            "UPDATE p SET v = 'renamed' WHERE id = 5",
            "SELECT * FROM c2 ORDER BY tag",
            "SELECT * FROM p ORDER BY id",
            "PRAGMA foreign_key_check",
            "PRAGMA integrity_check",
        };
        SqliteScriptDifferential.AssertSameTranscript(script.ToArray());
    }

    [Fact]
    public void ChildInsertAndUpdate_RequireAParentRow()
    {
        var script = new System.Collections.Generic.List<string>(Schema)
        {
            "PRAGMA foreign_keys = ON",
            "INSERT INTO p VALUES(1, 'a', 'one')",
            "INSERT INTO c1 VALUES(98, 'bad')",
            "INSERT INTO c1 VALUES('1', 'text key')",
            "INSERT INTO c2 VALUES('zz', 'bad')",
            "INSERT INTO c2 VALUES('a', 'good'), (NULL, 'null key')",
            "INSERT INTO c2 SELECT 'missing', 'from select'",
            "UPDATE c2 SET pcode = 'nope' WHERE tag = 'good'",
            "UPDATE c2 SET tag = 'still good' WHERE tag = 'good'",
            "SELECT * FROM c1 ORDER BY tag",
            "SELECT * FROM c2 ORDER BY tag",
        };
        SqliteScriptDifferential.AssertSameTranscript(script.ToArray());
    }

    [Fact]
    public void SelfReferencesMultiColumnKeysAndChains_FollowSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE emp(id INTEGER PRIMARY KEY, boss REFERENCES emp(id) ON DELETE CASCADE)",
            "INSERT INTO emp VALUES(1, 1)",
            "INSERT INTO emp VALUES(2, 1), (3, 2), (4, 3)",
            "INSERT INTO emp VALUES(5, 9)",
            "DELETE FROM emp WHERE id = 2",
            "SELECT * FROM emp ORDER BY id",
            "CREATE TABLE pk2(a, b, PRIMARY KEY(a, b))",
            "CREATE TABLE ck2(x, y, FOREIGN KEY(x, y) REFERENCES pk2 ON DELETE SET NULL)",
            "INSERT INTO pk2 VALUES(1, 'a'), (2, 'b')",
            "INSERT INTO ck2 VALUES(1, 'a'), (2, 'b'), (NULL, 'zz')",
            "INSERT INTO ck2 VALUES(1, 'b')",
            "DELETE FROM pk2 WHERE a = 1",
            "SELECT * FROM ck2 ORDER BY y",
            "CREATE TABLE gp(id INTEGER PRIMARY KEY)",
            "CREATE TABLE pa(id INTEGER PRIMARY KEY, g REFERENCES gp ON DELETE CASCADE)",
            "CREATE TABLE ch(id INTEGER PRIMARY KEY, p REFERENCES pa ON DELETE CASCADE)",
            "INSERT INTO gp VALUES(1)",
            "INSERT INTO pa VALUES(10, 1), (11, 1)",
            "INSERT INTO ch VALUES(100, 10), (101, 11)",
            "DELETE FROM gp",
            "SELECT count(*) FROM pa",
            "SELECT count(*) FROM ch",
            "CREATE TABLE nk(k TEXT)",
            "CREATE TABLE bad(r REFERENCES nk(k))",
            "INSERT INTO bad VALUES('x')");
    }

    [Fact]
    public void DeferredConstraints_AreCheckedAtCommit()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE d(pid REFERENCES p DEFERRABLE INITIALLY DEFERRED)",
            "BEGIN",
            "INSERT INTO d VALUES(1)",
            "INSERT INTO p VALUES(1)",
            "COMMIT",
            "SELECT * FROM d",
            "BEGIN",
            "INSERT INTO d VALUES(2)",
            "COMMIT",
            "SELECT * FROM d ORDER BY pid",
            "INSERT INTO p VALUES(2)",
            "COMMIT",
            "INSERT INTO d VALUES(3)",
            "SELECT * FROM d ORDER BY pid");
    }

    [Fact]
    public void ForeignKeyList_ReportsEveryColumnAndAction()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(a, b, PRIMARY KEY(a, b))",
            "CREATE TABLE q(x PRIMARY KEY)",
            "CREATE TABLE c(m, n, o REFERENCES q ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED, FOREIGN KEY(m, n) REFERENCES p(a, b) ON UPDATE SET NULL)",
            "CREATE TABLE d(z REFERENCES q(x) ON DELETE NO ACTION ON UPDATE RESTRICT, w REFERENCES q ON DELETE SET DEFAULT)",
            "PRAGMA foreign_key_list(c)",
            "PRAGMA foreign_key_list(d)");
    }

    [Fact]
    public void TriggersOnMultiRowStatements_SeeEachRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE a(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE log(x, y)",
            "CREATE TRIGGER a_ad AFTER DELETE ON a BEGIN INSERT INTO log VALUES('d', OLD.id); END",
            "CREATE TRIGGER a_au AFTER UPDATE ON a BEGIN INSERT INTO log VALUES(OLD.v, NEW.v); END",
            "INSERT INTO a VALUES(1, 'x'), (2, 'y'), (3, 'z')",
            "UPDATE a SET v = v || '!'",
            "DELETE FROM a",
            "SELECT * FROM log ORDER BY rowid");
    }
}
