using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaSqlTextDifferentialTests : IDisposable
{
    private static readonly string[] Statements =
    {
        "CREATE TABLE IF NOT EXISTS t1 (a INTEGER, b TEXT);  ",
        "create table  t2(x)   ;",
        "CREATE TABLE main.t3(a) ;",
        "CREATE TABLE \"Q t\"(a)",
        "CREATE INDEX IF NOT EXISTS i1 ON t1(a);",
        "CREATE UNIQUE INDEX i2 ON t1(b) ;",
        "create index main.i3 on t1(a, b)",
        "CREATE VIEW IF NOT EXISTS v1 AS SELECT a FROM t1;",
        "create view main.v2 as select 1;",
        "CREATE TRIGGER IF NOT EXISTS tr1 AFTER INSERT ON t1 BEGIN INSERT INTO t2 VALUES (new.a); END;",
        "create trigger main.tr2 after delete on t1 begin select 1; end",
    };

    private readonly SqliteDifferentialHarness _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void StoredCreateText_MatchesSqlite()
    {
        foreach (string sql in Statements)
            _db.ExecBoth(sql);

        Assert.Equal(
            Catalog(_db.QuerySqlite("SELECT type, name, sql FROM sqlite_master ORDER BY name")),
            Catalog(DbHelper.Query(_db.Satsavi, "SELECT type, name, sql FROM satsavi_master ORDER BY name")));
    }

    [Fact]
    public void StoredCreateText_SurvivesReopen()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "schema.satsavi");
        try
        {
            using (SatsaviConnection first = DbHelper.OpenFile(path))
            {
                foreach (string sql in Statements)
                    DbHelper.Exec(first, sql);
                DbHelper.Exec(first, "INSERT INTO t1 VALUES (1, 'x')");
            }

            using SatsaviConnection reopened = DbHelper.OpenFile(path);
            Assert.Equal("CREATE TABLE t1 (a INTEGER, b TEXT)", DbHelper.Scalar(reopened, "SELECT sql FROM satsavi_master WHERE name = 't1'"));
            Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM t2"));
            Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT a FROM v1"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static List<string> Catalog(List<string[]> rows)
    {
        var lines = new List<string>(rows.Count);
        foreach (string[] row in rows)
            lines.Add(string.Join("|", row));
        return lines;
    }
}
