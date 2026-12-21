using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedVirtualTableDifferentialTests : IDisposable
{
    private readonly AttachedDatabaseFeatureScript _script = new();

    public void Dispose() => _script.Dispose();

    private void AssertSame(string main, params string[] statements)
        => _script.AssertSame(main, statements);

    private const string FtsRows = "SELECT rowid, title, body FROM aux.d ORDER BY rowid";
    private const string RTreeRows = "SELECT id, x0, x1, y0, y1 FROM aux.r ORDER BY id";

    [Fact]
    public void AttachedFts5_InsertsQueriesAndPersistsInTheAttachedFile()
    {
        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE VIRTUAL TABLE aux.d USING fts5(title, body)",
            "SELECT count(*) FROM main.{master}",
            "SELECT type, name FROM aux.{master} WHERE name = 'd'",
            "INSERT INTO aux.d VALUES('hello world', 'first document'), ('goodbye', 'second hello')",
            "INSERT INTO d(title, body) VALUES('unqualified', 'third entry')",
            FtsRows,
            "SELECT rowid, title FROM aux.d WHERE d MATCH 'hello' ORDER BY rowid",
            "SELECT rowid FROM d WHERE d MATCH 'third'",
            "SELECT rowid FROM aux.d WHERE body MATCH 'hello'",
            "SELECT rowid FROM aux.d('goodbye')",
            "SELECT rowid FROM d('third') AS q",
            "SELECT rowid FROM main.d('goodbye')",
            "SELECT group_concat(value) FROM aux.json_each('[1,2]')",
            "SELECT highlight(d, 0, '[', ']') FROM aux.d WHERE d MATCH 'hello' ORDER BY rowid",
            "SELECT count(*) FROM aux.d",
            "UPDATE aux.d SET body = 'changed text' WHERE rowid = 2",
            "DELETE FROM aux.d WHERE rowid = 1",
            "BEGIN",
            "INSERT INTO aux.d VALUES('rolled', 'back')",
            "ROLLBACK",
            "SAVEPOINT s",
            "INSERT INTO aux.d VALUES('inner', 'savepoint')",
            "ROLLBACK TO s",
            "RELEASE s",
            "INSERT INTO aux.d(rowid, title, body) VALUES(10, 'kept', 'row')",
            FtsRows,
            "SELECT rowid FROM aux.d WHERE d MATCH 'changed OR kept' ORDER BY rowid",
            "CREATE VIRTUAL TABLE aux.d USING fts5(x)",
            "CREATE VIRTUAL TABLE IF NOT EXISTS aux.d USING fts5(x)",
            "CREATE VIRTUAL TABLE d USING fts5(x)",
            "INSERT INTO main.d VALUES('main row')",
            "SELECT x FROM main.d WHERE d MATCH 'main'",
            "SELECT rowid FROM aux.d WHERE d MATCH 'main'",
            "DETACH DATABASE aux",
            "SELECT count(*) FROM d",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            FtsRows,
            "SELECT rowid FROM aux.d WHERE d MATCH 'kept'",
            "INSERT INTO aux.d VALUES('after', 'reattach')",
            "SELECT rowid FROM aux.d WHERE d MATCH 'reattach'");

        AssertSame("aux",
            "SELECT rowid, title, body FROM d ORDER BY rowid",
            "SELECT rowid FROM d WHERE d MATCH 'reattach OR changed' ORDER BY rowid",
            "PRAGMA integrity_check");

        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "DROP TABLE aux.d",
            "SELECT count(*) FROM aux.{master}",
            "SELECT x FROM d");
    }

    [Fact]
    public void AttachedRTree_InsertsQueriesAndPersistsInTheAttachedFile()
    {
        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE VIRTUAL TABLE aux.r USING rtree(id, x0, x1, y0, y1)",
            "SELECT count(*) FROM main.{master}",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM aux.{master} WHERE name IN ('r', 'r_rowid') ORDER BY name)",
            "INSERT INTO aux.r VALUES(1, 0, 10, 0, 10), (2, 5, 15, 5, 15), (3, 20, 30, 20, 30)",
            "INSERT INTO r VALUES(NULL, 1, 2, 1, 2)",
            RTreeRows,
            "SELECT id FROM aux.r WHERE x0 <= 7 AND x1 >= 6 ORDER BY id",
            "SELECT id FROM r WHERE id = 3",
            "SELECT count(*) FROM aux.r",
            "INSERT INTO aux.r VALUES(1, 0, 1, 0, 1)",
            "INSERT INTO aux.r VALUES(5, 0, 1, 0, 1), (1, 0, 1, 0, 1)",
            "UPDATE aux.r SET x1 = 12.5 WHERE id = 1",
            "DELETE FROM aux.r WHERE id = 2",
            "BEGIN",
            "INSERT INTO aux.r VALUES(9, 0, 1, 0, 1)",
            "ROLLBACK",
            RTreeRows,
            "CREATE TABLE aux.r_rowid(x)",
            "CREATE VIRTUAL TABLE r USING rtree(id, a, b)",
            "INSERT INTO main.r VALUES(7, 1, 2)",
            "SELECT id FROM main.r",
            "SELECT id FROM aux.r ORDER BY id",
            "DETACH DATABASE aux",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            RTreeRows,
            "SELECT id FROM aux.r WHERE x0 >= 19");

        AssertSame("aux",
            "SELECT id, x0, x1, y0, y1 FROM r ORDER BY id",
            "PRAGMA integrity_check");

        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "DROP TABLE aux.r",
            "SELECT count(*) FROM aux.{master}",
            "SELECT id FROM r");
    }

    [Fact]
    public void AttachedFts5Vocab_ReadsItsOwnDatabase()
    {
        AssertSame("main",
            "ATTACH DATABASE ':memory:' AS mem",
            "CREATE VIRTUAL TABLE mem.d USING fts5(body)",
            "CREATE VIRTUAL TABLE mem.v USING fts5vocab(d, 'row')",
            "INSERT INTO mem.d VALUES('alpha beta'), ('beta gamma')",
            "SELECT term, doc, cnt FROM mem.v ORDER BY term",
            "SELECT count(*) FROM main.{master}");
    }

    [Fact]
    public void AttachedVirtualTables_SeeCommitsOfOtherConnections()
    {
        string auxPath = _script.PathFor("t", "aux");
        using var attached = DbHelper.OpenFile(_script.PathFor("t", "main"));
        DbHelper.Exec(attached, $"ATTACH DATABASE '{auxPath}' AS aux");
        DbHelper.Exec(attached, "CREATE VIRTUAL TABLE aux.d USING fts5(body)");
        DbHelper.Exec(attached, "CREATE VIRTUAL TABLE aux.r USING rtree(id, x0, x1)");
        DbHelper.Exec(attached, "INSERT INTO aux.d VALUES('alpha')");
        DbHelper.Exec(attached, "INSERT INTO aux.r VALUES(1, 0, 1)");
        Assert.Equal("1", DbHelper.Scalar(attached, "SELECT rowid FROM aux.d WHERE d MATCH 'alpha'"));
        Assert.Equal("1", DbHelper.Scalar(attached, "SELECT count(*) FROM aux.r"));

        using (var direct = DbHelper.OpenFile(auxPath))
        {
            DbHelper.Exec(direct, "INSERT INTO d VALUES('beta')");
            DbHelper.Exec(direct, "DELETE FROM d WHERE rowid = 1");
            DbHelper.Exec(direct, "INSERT INTO r VALUES(2, 5, 6)");
        }

        Assert.Equal("2", DbHelper.Scalar(attached, "SELECT group_concat(rowid) FROM aux.d WHERE d MATCH 'alpha OR beta'"));
        Assert.Equal("1,2", DbHelper.Scalar(attached, "SELECT group_concat(id) FROM (SELECT id FROM aux.r ORDER BY id)"));
        Assert.Equal("2", DbHelper.Scalar(attached, "SELECT id FROM aux.r WHERE x0 >= 4"));

        DbHelper.Exec(attached, "INSERT INTO aux.d VALUES('gamma')");
        using var reader = DbHelper.OpenFile(auxPath);
        Assert.Equal("2,3", DbHelper.Scalar(reader, "SELECT group_concat(id) FROM (SELECT rowid AS id FROM d ORDER BY rowid)"));
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    [Fact]
    public void TempVirtualTables_WorkAndAreNeverPersisted()
    {
        AssertSame("main",
            "CREATE TABLE t(a)",
            "CREATE VIRTUAL TABLE temp.d USING fts5(body)",
            "CREATE VIRTUAL TABLE temp.r USING rtree(id, x0, x1)",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM {temp_master} WHERE name IN ('d', 'r', 'r_rowid') ORDER BY name)",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM main.{master} ORDER BY name)",
            "INSERT INTO d VALUES('temporary words'), ('other words')",
            "INSERT INTO temp.r VALUES(1, 0, 5), (2, 10, 20)",
            "SELECT rowid FROM d WHERE d MATCH 'temporary'",
            "SELECT rowid FROM temp.d WHERE d MATCH 'words' ORDER BY rowid",
            "SELECT id FROM r WHERE x1 > 6",
            "BEGIN",
            "DELETE FROM temp.d",
            "DELETE FROM temp.r WHERE id = 1",
            "ROLLBACK",
            "SELECT count(*) FROM d",
            "SELECT count(*) FROM r",
            "DROP TABLE temp.r",
            "SELECT * FROM r");

        AssertSame("main",
            "SELECT * FROM d",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM main.{master} ORDER BY name)");
    }
}
