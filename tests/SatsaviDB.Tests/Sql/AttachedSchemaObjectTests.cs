using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedSchemaObjectTests : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    public void Dispose() => _runner.Dispose();

    private static readonly string[] Setup =
    [
        "CREATE TABLE x(v, w)",
        "CREATE INDEX ix ON x(v)",
        "CREATE TABLE log(m)",
        "CREATE TRIGGER tr AFTER INSERT ON x BEGIN INSERT INTO log VALUES('main:' || NEW.v); END",
        "INSERT INTO x VALUES('m1', 1)",
        "ATTACH DATABASE '{dir}aux.db' AS aux",
        "CREATE TABLE aux.x(v UNIQUE, w)",
        "CREATE INDEX aux.ix ON x(w)",
        "CREATE TABLE aux.log(m)",
        "CREATE TRIGGER aux.tr AFTER INSERT ON x BEGIN INSERT INTO log VALUES('aux:' || NEW.v); END",
        "CREATE VIEW aux.vx AS SELECT v FROM x ORDER BY v",
        "INSERT INTO aux.x VALUES('a1', 10)",
        "INSERT INTO aux.x VALUES('a2', 20)",
        "INSERT INTO main.x VALUES('m2', 2)",
    ];

    private static readonly string[] Checks =
    [
        "SELECT group_concat(m, ',') FROM (SELECT m FROM main.log ORDER BY rowid)",
        "SELECT group_concat(m, ',') FROM (SELECT m FROM aux.log ORDER BY rowid)",
        "SELECT group_concat(v, ',') FROM aux.vx",
        "SELECT v FROM aux.x WHERE w = 20",
        "SELECT v FROM main.x WHERE v = 'm2'",
        "SELECT count(*) FROM aux.x WHERE v = 'a1'",
        "INSERT INTO aux.x VALUES('a1', 99)",
        "SELECT count(*) FROM aux.x",
        "SELECT name, tbl_name, type FROM aux.{master} WHERE name NOT LIKE 'sqlite_autoindex%' ORDER BY name",
        "SELECT name, tbl_name, type FROM main.{master} WHERE name NOT LIKE 'sqlite_autoindex%' ORDER BY name",
        "PRAGMA aux.index_info(ix)",
        "PRAGMA main.index_list(x)",
    ];

    [Fact]
    public void AttachedIndexesTriggersAndViews_WorkAndSurviveReattach()
    {
        string[] script = [.. Setup, .. Checks];
        Assert.Equal(_runner.RunSqlite(script), _runner.RunSatsavi(script));

        string[] reopened = ["ATTACH DATABASE '{dir}aux.db' AS aux", "INSERT INTO aux.x VALUES('a3', 30)", .. Checks];
        Assert.Equal(_runner.RunSqlite(reopened), _runner.RunSatsavi(reopened));

        using var direct = DbHelper.OpenFile(_runner.PathFor("t", "aux"));
        Assert.Equal("ok", DbHelper.Scalar(direct, "PRAGMA integrity_check"));
        Assert.Equal("a1,a2,a3", DbHelper.Scalar(direct, "SELECT group_concat(v, ',') FROM vx"));
        using var main = DbHelper.OpenFile(_runner.PathFor("t", "main"));
        Assert.Equal("ok", DbHelper.Scalar(main, "PRAGMA integrity_check"));
    }

    public static TheoryData<string> DdlScripts => new()
    {
        "DROP TABLE aux.x;SELECT count(*) FROM main.x;SELECT count(*) FROM aux.x",
        "DROP INDEX aux.ix;SELECT name FROM main.{master} WHERE type='index';SELECT count(*) FROM aux.{master} WHERE type='index' AND name NOT LIKE 'sqlite_autoindex%'",
        "DROP TRIGGER aux.tr;INSERT INTO aux.x VALUES('a9', 9);INSERT INTO main.x VALUES('m9', 9);SELECT group_concat(m, ',') FROM aux.log;SELECT group_concat(m, ',') FROM main.log",
        "DROP TRIGGER main.tr;INSERT INTO aux.x VALUES('a9', 9);INSERT INTO main.x VALUES('m9', 9);SELECT group_concat(m, ',') FROM aux.log;SELECT group_concat(m, ',') FROM main.log",
        "DROP INDEX main.ix;SELECT count(*) FROM aux.{master} WHERE name='ix'",
        "DROP VIEW aux.vx;SELECT count(*) FROM aux.{master} WHERE type='view'",
        "ALTER TABLE aux.x ADD COLUMN z DEFAULT 7;SELECT group_concat(z) FROM aux.x;SELECT count(*) FROM pragma_table_info('x')",
        "ALTER TABLE aux.x RENAME TO y;SELECT count(*) FROM aux.y;SELECT count(*) FROM main.x;SELECT name FROM aux.{master} WHERE type='table' ORDER BY name",
        "ALTER TABLE aux.x RENAME COLUMN w TO ww;SELECT sum(ww) FROM aux.x;SELECT sum(w) FROM main.x",
        "CREATE INDEX aux.ix ON x(v)",
        "CREATE INDEX aux.ix2 ON x(v);CREATE INDEX ix2 ON x(w);SELECT count(*) FROM main.{master} WHERE name='ix2';SELECT count(*) FROM aux.{master} WHERE name='ix2'",
        "CREATE TABLE aux.log(z)",
        "CREATE TABLE aux.fresh AS SELECT v FROM x;SELECT group_concat(v) FROM aux.fresh",
        "DELETE FROM aux.x;SELECT count(*) FROM aux.x;SELECT count(*) FROM main.x",
        "UPDATE aux.x SET v = 'a2' WHERE v = 'a1'",
        "REINDEX aux.ix;SELECT v FROM aux.x WHERE w = 10",
        "CREATE TABLE nosuch.t(a)",
        "DROP TABLE nosuch.t",
    };

    [Theory]
    [MemberData(nameof(DdlScripts))]
    public void AttachedDdl_ChangesOnlyItsOwnDatabase(string script)
    {
        string[] statements = [.. Setup, .. script.Split(';')];
        Assert.Equal(_runner.RunSqlite(statements), _runner.RunSatsavi(statements));
        Assert.Equal(_runner.RunSqlite([.. Checks[..2], .. Checks[8..10]]), _runner.RunSatsavi([.. Checks[..2], .. Checks[8..10]]));

        string[] reopened = ["ATTACH DATABASE '{dir}aux.db' AS aux", .. Checks[8..10], "PRAGMA aux.integrity_check", "PRAGMA main.integrity_check"];
        Assert.Equal(_runner.RunSqlite(reopened), _runner.RunSatsavi(reopened));
    }

    [Fact]
    public void DdlOnAttachedFileByAnotherConnection_IsSeenByTheAttachingConnection()
    {
        string auxPath = _runner.PathFor("t", "aux");
        using var attaching = DbHelper.OpenFile(_runner.PathFor("t", "main"));
        DbHelper.Exec(attaching, $"ATTACH DATABASE '{auxPath}' AS aux");
        DbHelper.Exec(attaching, "CREATE TABLE aux.t(a)");
        DbHelper.Exec(attaching, "INSERT INTO aux.t VALUES (1)");

        using (var other = DbHelper.OpenFile(auxPath))
        {
            DbHelper.Exec(other, "CREATE UNIQUE INDEX tu ON t(a)");
            DbHelper.Exec(other, "CREATE TABLE u(b)");
            DbHelper.Exec(other, "INSERT INTO u VALUES (5)");
        }

        Assert.Equal("5", DbHelper.Scalar(attaching, "SELECT b FROM aux.u"));
        var duplicate = Assert.Throws<SatsaviException>(() => DbHelper.Exec(attaching, "INSERT INTO aux.t VALUES (1)"));
        Assert.Equal(ResultCode.Constraint, duplicate.ResultCode);

        using (var other = DbHelper.OpenFile(auxPath))
            DbHelper.Exec(other, "INSERT INTO t VALUES (2)");
        var second = Assert.Throws<SatsaviException>(() => DbHelper.Exec(attaching, "INSERT INTO aux.t VALUES (2)"));
        Assert.Equal(ResultCode.Constraint, second.ResultCode);
        Assert.Equal("2", DbHelper.Scalar(attaching, "SELECT count(*) FROM aux.t"));
    }
}
