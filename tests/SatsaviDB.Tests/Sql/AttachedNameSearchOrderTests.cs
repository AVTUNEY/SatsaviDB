using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedNameSearchOrderTests : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    public void Dispose() => _runner.Dispose();

    private static readonly string[] Setup =
    [
        "ATTACH DATABASE '{dir}a.db' AS a",
        "ATTACH DATABASE '{dir}b.db' AS b",
        "CREATE TABLE a.onlyaux(v)",
        "INSERT INTO a.onlyaux VALUES(1)",
        "CREATE TABLE b.onlyaux(v)",
        "INSERT INTO b.onlyaux VALUES(2)",
        "CREATE TABLE b.onlyb(v)",
        "INSERT INTO b.onlyb VALUES('b')",
        "CREATE TABLE both1(v)",
        "INSERT INTO both1 VALUES('main')",
        "CREATE TABLE a.both1(v)",
        "INSERT INTO a.both1 VALUES('aux')",
        "CREATE TABLE a.t3(v)",
    ];

    public static TheoryData<string> Scripts => new()
    {
        "SELECT * FROM onlyaux",
        "SELECT * FROM onlyb",
        "SELECT * FROM both1",
        "SELECT a.both1.v, main.both1.v FROM a.both1, main.both1",
        "SELECT count(*) FROM a.both1 JOIN main.both1 ON a.both1.v <> main.both1.v",
        "SELECT both1.v FROM a.both1, main.both1",
        "SELECT b.both1.v FROM a.both1",
        "SELECT a.both1.v FROM a.both1",
        "SELECT main.both1.v FROM both1",
        "SELECT a.onlyaux.v FROM onlyaux",
        "SELECT v FROM main.both1 WHERE EXISTS (SELECT 1 FROM a.t3 WHERE a.both1.v IS NULL)",
        "SELECT (SELECT max(v) FROM onlyaux) + (SELECT max(v) FROM b.onlyaux)",
        "INSERT INTO onlyaux VALUES(10);SELECT group_concat(v) FROM a.onlyaux;SELECT group_concat(v) FROM b.onlyaux",
        "UPDATE onlyaux SET v = v + 100;SELECT group_concat(v) FROM a.onlyaux;SELECT group_concat(v) FROM b.onlyaux",
        "DELETE FROM onlyaux;SELECT count(*) FROM a.onlyaux;SELECT count(*) FROM b.onlyaux",
        "INSERT INTO both1 VALUES('m2');SELECT count(*) FROM main.both1;SELECT count(*) FROM a.both1",
        "CREATE VIEW mv AS SELECT * FROM onlyaux;SELECT * FROM mv",
        "CREATE VIEW a.av AS SELECT * FROM both1;SELECT * FROM a.av",
        "CREATE TRIGGER mtr AFTER INSERT ON both1 BEGIN INSERT INTO onlyaux VALUES(99); END;INSERT INTO main.both1 VALUES('m3');SELECT count(*) FROM main.both1",
        "CREATE TRIGGER a.atr AFTER INSERT ON t3 BEGIN INSERT INTO both1 VALUES('trig'); END;INSERT INTO a.t3 VALUES(1);SELECT group_concat(v) FROM a.both1;SELECT group_concat(v) FROM main.both1",
        "CREATE INDEX ixo ON onlyaux(v)",
        "CREATE INDEX a.ixa ON onlyaux(v);DROP INDEX ixa;SELECT count(*) FROM a.{master} WHERE type = 'index'",
        "CREATE TRIGGER t2 AFTER INSERT ON onlyaux BEGIN SELECT 1; END",
        "ALTER TABLE onlyaux ADD COLUMN w;SELECT count(*) FROM pragma_table_info('onlyaux');PRAGMA table_info(onlyaux)",
        "DROP TABLE onlyaux;SELECT * FROM onlyaux;DROP TABLE onlyaux;SELECT * FROM onlyaux",
        "CREATE TABLE onlyaux(v);INSERT INTO onlyaux VALUES('m');SELECT * FROM onlyaux;SELECT * FROM a.onlyaux",
        "DETACH DATABASE a;SELECT * FROM onlyaux;SELECT * FROM both1",
        "SELECT x.v FROM onlyaux AS x",
        "WITH onlyaux(v) AS (SELECT 'cte') SELECT * FROM onlyaux",
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public void UnqualifiedNames_SearchMainThenAttachedInOrderLikeSqlite(string script)
    {
        string[] statements = [.. Setup, .. script.Split(';')];
        Assert.Equal(_runner.RunSqlite(statements), _runner.RunSatsavi(statements));
    }

    [Fact]
    public void PreparedStatement_RebindsAfterAttachAndDetach()
    {
        using var connection = DbHelper.OpenFile(_runner.PathFor("t", "main"));
        using var command = connection.CreateCommand("SELECT count(*) FROM onlyaux");
        Assert.Throws<SatsaviException>(() => command.ExecuteScalar());
        DbHelper.Exec(connection, $"ATTACH DATABASE '{_runner.PathFor("t", "a")}' AS a");
        DbHelper.Exec(connection, "CREATE TABLE a.onlyaux(v)");
        DbHelper.Exec(connection, "INSERT INTO a.onlyaux VALUES (1), (2)");
        Assert.Equal(2L, command.ExecuteScalar());
        DbHelper.Exec(connection, "DETACH DATABASE a");
        Assert.Throws<SatsaviException>(() => command.ExecuteScalar());
    }
}
