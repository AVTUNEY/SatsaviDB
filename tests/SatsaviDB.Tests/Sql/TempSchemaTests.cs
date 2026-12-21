using Xunit;

namespace SatsaviDB.Tests;

public sealed class TempSchemaTests : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    public void Dispose() => _runner.Dispose();

    private static readonly string[] Setup =
    [
        "CREATE TABLE t(a)",
        "CREATE INDEX ti ON t(a)",
        "CREATE TRIGGER ttr AFTER DELETE ON t BEGIN SELECT 1; END",
        "INSERT INTO t VALUES (1)",
    ];

    private static readonly string[] Catalog =
    [
        "SELECT group_concat(name, ',') FROM (SELECT name FROM main.{master} ORDER BY name)",
        "SELECT group_concat(type || ':' || name || ':' || tbl_name || ':' || sql, ';') FROM (SELECT * FROM {temp_master} ORDER BY name)",
        "SELECT count(*) FROM pragma_table_info('t')",
        "INSERT INTO t VALUES (2)",
        "SELECT group_concat(a, ',') FROM (SELECT a FROM t ORDER BY a)",
        "SELECT group_concat(a, ',') FROM (SELECT a FROM main.t ORDER BY a)",
    ];

    [Theory]
    [InlineData("CREATE TEMP TABLE tt(x)")]
    [InlineData("CREATE TEMPORARY TABLE tt(x)")]
    [InlineData("CREATE TABLE temp.tt(x)")]
    [InlineData("CREATE TEMP TABLE IF NOT EXISTS t(x)")]
    [InlineData("CREATE TEMP VIEW tv AS SELECT 1")]
    [InlineData("CREATE TEMP TRIGGER ttr AFTER INSERT ON t BEGIN DELETE FROM t; END")]
    [InlineData("CREATE TRIGGER temp.ttr AFTER INSERT ON t BEGIN DELETE FROM t; END")]
    [InlineData("CREATE INDEX temp.ti ON t(a)")]
    [InlineData("DROP TABLE temp.t")]
    [InlineData("ALTER TABLE temp.t ADD COLUMN b")]
    [InlineData("CREATE VIEW temp.tv AS SELECT 1")]
    [InlineData("DROP INDEX temp.ti")]
    [InlineData("DROP TRIGGER temp.ttr")]
    [InlineData("CREATE TEMP TABLE main.x(a)")]
    [InlineData("CREATE TABLE temporary.x(a)")]
    [InlineData("CREATE TEMP TABLE t(b);CREATE INDEX temp.ti ON t(b);DROP INDEX ti;DROP TABLE t")]
    public void TempObjects_MatchSqliteAndAreNeverPersisted(string script)
    {
        string[] statements = [.. Setup, .. script.Split(';'), .. Catalog];
        Assert.Equal(_runner.RunSqlite(statements), _runner.RunSatsavi(statements));

        string[] reopened = [.. Catalog, "PRAGMA integrity_check", "PRAGMA database_list"];
        Assert.Equal(Normalize(_runner.RunSqlite(reopened), "s"), Normalize(_runner.RunSatsavi(reopened), "t"));
    }

    [Fact]
    public void TempVirtualTable_LivesInTempAndIsNeverPersisted()
    {
        string path = _runner.PathFor("t", "main");
        using (var connection = DbHelper.OpenFile(path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(a)");
            DbHelper.Exec(connection, "CREATE VIRTUAL TABLE temp.tv USING fts5(a)");
            DbHelper.Exec(connection, "INSERT INTO tv VALUES('temporary')");
            Assert.Equal("1", DbHelper.Scalar(connection, "SELECT rowid FROM tv WHERE tv MATCH 'temporary'"));
            Assert.Equal("t", DbHelper.Scalar(connection, "SELECT group_concat(name) FROM satsavi_master"));
            Assert.Equal("tv,tv_content", DbHelper.Scalar(connection,
                "SELECT group_concat(name) FROM (SELECT name FROM satsavi_temp_master ORDER BY name)"));
        }

        using var reopened = DbHelper.OpenFile(path);
        Assert.Equal("t", DbHelper.Scalar(reopened, "SELECT group_concat(name) FROM satsavi_master"));
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Scalar(reopened, "SELECT * FROM tv"));
        Assert.Equal("no such table: tv", error.Message);
    }

    [Theory]
    [InlineData("CREATE TEMP INDEX ti ON t(a)")]
    [InlineData("CREATE TEMP VIRTUAL TABLE tv USING fts5(a)")]
    public void TempIndexAndVirtualTable_AreSyntaxErrorsLikeSqlite(string sql)
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, sql));
        Assert.StartsWith("Parse error", error.Message, StringComparison.Ordinal);
        Assert.Equal("t", DbHelper.Scalar(connection, "SELECT group_concat(name) FROM satsavi_master"));
    }

    public static TheoryData<string> Scripts => new()
    {
        "CREATE TEMP TABLE t(a);INSERT INTO t VALUES (10);SELECT * FROM t;SELECT * FROM main.t;SELECT * FROM temp.t",
        "CREATE TEMP TABLE t(a);UPDATE t SET a = 5;DELETE FROM main.t WHERE a = 1;SELECT count(*) FROM main.t;SELECT count(*) FROM temp.t",
        "CREATE TEMP TABLE t(a);DROP TABLE t;SELECT * FROM t;DROP TABLE t;SELECT * FROM t",
        "CREATE TEMP TABLE log(m);CREATE TABLE log(m);CREATE TRIGGER mt AFTER INSERT ON t BEGIN INSERT INTO log VALUES('main'); END;INSERT INTO t VALUES (2);SELECT count(*) FROM main.log;SELECT count(*) FROM temp.log",
        "CREATE TEMP TABLE log(m);CREATE TEMP TRIGGER tt AFTER INSERT ON main.t BEGIN INSERT INTO log VALUES(NEW.a); END;INSERT INTO t VALUES (7);SELECT group_concat(m) FROM temp.log",
        "CREATE VIEW mv AS SELECT count(*) FROM t;CREATE TEMP TABLE t(a);SELECT * FROM mv",
        "CREATE TEMP TABLE t(a);CREATE TEMP VIEW tv AS SELECT count(*) FROM t;SELECT * FROM tv;INSERT INTO t VALUES (1),(2);SELECT * FROM tv",
        "CREATE TEMP TABLE u(x UNIQUE, y);INSERT INTO u VALUES (1, 'a');INSERT INTO u VALUES (1, 'b');CREATE INDEX temp.uy ON u(y);SELECT x FROM u WHERE y = 'a'",
        "BEGIN;CREATE TEMP TABLE r(x);INSERT INTO r VALUES (1);ROLLBACK;SELECT * FROM r",
        "CREATE TEMP TABLE r(x);BEGIN;INSERT INTO r VALUES (1);SAVEPOINT s;INSERT INTO r VALUES (2);INSERT INTO t VALUES (2);ROLLBACK TO s;COMMIT;SELECT group_concat(x) FROM r;SELECT count(*) FROM main.t",
        "CREATE TEMP TABLE r(x NOT NULL);INSERT INTO r VALUES (1),(NULL);SELECT count(*) FROM r",
        "CREATE TEMP TABLE r(x);PRAGMA database_list",
        "CREATE TEMP TABLE r(x);ALTER TABLE r ADD COLUMN y DEFAULT 3;ALTER TABLE r RENAME TO r2;INSERT INTO r2(x) VALUES (1);SELECT * FROM r2",
        "CREATE TEMP TABLE r(x);DETACH DATABASE temp",
        "ATTACH DATABASE '{dir}aux.db' AS aux;CREATE TABLE aux.s(v);INSERT INTO aux.s VALUES ('aux');CREATE TEMP TABLE s(v);INSERT INTO s VALUES ('temp');SELECT * FROM s;SELECT * FROM aux.s;PRAGMA database_list",
        "CREATE TEMP TABLE r(x);INSERT INTO r SELECT a FROM main.t;CREATE TEMP TABLE c AS SELECT * FROM r;SELECT * FROM c",
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public void TempSchema_BehavesLikeSqlite(string script)
    {
        string[] statements = [.. Setup, .. script.Split(';')];
        Assert.Equal(Normalize(_runner.RunSqlite(statements), "s"), Normalize(_runner.RunSatsavi(statements), "t"));
    }

    [Fact]
    public void TempObjects_AreInvisibleToOtherConnectionsAndDropOnClose()
    {
        string path = _runner.PathFor("t", "main");
        using (var connection = DbHelper.OpenFile(path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(a)");
            DbHelper.Exec(connection, "CREATE TEMP TABLE t(a)");
            DbHelper.Exec(connection, "CREATE TEMP TABLE only_temp(b)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES ('temp')");
            DbHelper.Exec(connection, "INSERT INTO only_temp VALUES (1)");

            using var other = DbHelper.OpenFile(path);
            Assert.Equal("0", DbHelper.Scalar(other, "SELECT count(*) FROM t"));
            Assert.Throws<SatsaviException>(() => DbHelper.Query(other, "SELECT * FROM only_temp"));
            DbHelper.Exec(other, "CREATE TABLE m(x)");
            Assert.Equal("temp", DbHelper.Scalar(connection, "SELECT a FROM t"));
            Assert.Equal("1", DbHelper.Scalar(connection, "SELECT b FROM only_temp"));
            Assert.Equal("0", DbHelper.Scalar(connection, "SELECT count(*) FROM m"));
        }

        using var reopened = DbHelper.OpenFile(path);
        Assert.Equal("0", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
        Assert.Throws<SatsaviException>(() => DbHelper.Query(reopened, "SELECT * FROM only_temp"));
        Assert.Equal(["m", "t"], DbHelper.Column(reopened, "SELECT name FROM satsavi_master ORDER BY name"));
        Assert.Equal(["0", "main", SatsaviDB.IO.CanonicalFilePath.Resolve(path)],
            Assert.Single(DbHelper.Query(reopened, "PRAGMA database_list")));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    private List<string> Normalize(List<string> results, string engine)
    {
        string resolved = SatsaviDB.IO.CanonicalFilePath.Resolve(_runner.Directory) + Path.DirectorySeparatorChar + engine + "-";
        return results.Select(result => result.Replace(resolved, "{dir}")).ToList();
    }
}
