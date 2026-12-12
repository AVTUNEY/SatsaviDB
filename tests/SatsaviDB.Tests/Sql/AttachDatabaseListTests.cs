using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachDatabaseListTests : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    public void Dispose() => _runner.Dispose();

    [Fact]
    public void DatabaseList_ListsMainAndEveryAttachedDatabaseLikeSqlite()
    {
        string[] statements =
        [
            "PRAGMA database_list",
            "ATTACH DATABASE '{dir}one.db' AS one",
            "ATTACH DATABASE ':memory:' AS mem",
            "ATTACH DATABASE '' AS anon",
            "ATTACH DATABASE '{dir}two.db' AS two",
            "PRAGMA database_list",
            "DETACH DATABASE mem",
            "PRAGMA database_list",
        ];

        Assert.Equal(Normalize(_runner.RunSqlite(statements), "s"), Normalize(_runner.RunSatsavi(statements), "t"));
    }

    [Fact]
    public void MemoryAndAnonymousAttach_CreateNoFilesAndArePrivate()
    {
        string workingDirectory = Environment.CurrentDirectory;
        string isolated = Path.Combine(_runner.Directory, "cwd");
        Directory.CreateDirectory(isolated);
        Environment.CurrentDirectory = isolated;
        try
        {
            using var first = new SatsaviConnection(":memory:");
            first.Open();
            DbHelper.Exec(first, "ATTACH DATABASE ':memory:' AS m");
            DbHelper.Exec(first, "ATTACH DATABASE '' AS t");
            DbHelper.Exec(first, "CREATE TABLE m.a(v)");
            DbHelper.Exec(first, "CREATE TABLE t.b(v)");
            DbHelper.Exec(first, "INSERT INTO m.a VALUES (1)");
            DbHelper.Exec(first, "BEGIN");
            DbHelper.Exec(first, "INSERT INTO t.b VALUES (2)");
            DbHelper.Exec(first, "INSERT INTO m.a VALUES (3)");
            DbHelper.Exec(first, "ROLLBACK");
            Assert.Equal("1", DbHelper.Scalar(first, "SELECT group_concat(v) FROM m.a"));
            Assert.Equal("0", DbHelper.Scalar(first, "SELECT count(*) FROM t.b"));

            using var second = new SatsaviConnection(":memory:");
            second.Open();
            DbHelper.Exec(second, "ATTACH DATABASE ':memory:' AS m");
            Assert.Throws<SatsaviException>(() => DbHelper.Query(second, "SELECT * FROM m.a"));
            Assert.Empty(Directory.GetFiles(isolated));
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
        }
    }

    [Fact]
    public void AttachAndDetachErrors_MatchSqlite()
    {
        string[] statements =
        [
            "ATTACH DATABASE '{dir}one.db' AS one",
            "ATTACH DATABASE '{dir}two.db' AS one",
            "ATTACH DATABASE '{dir}two.db' AS main",
            "ATTACH DATABASE '{dir}two.db' AS temp",
            "DETACH DATABASE main",
            "DETACH DATABASE nosuch",
            "BEGIN",
            "ATTACH DATABASE '{dir}three.db' AS three",
            "CREATE TABLE three.t(v)",
            "COMMIT",
            "SELECT count(*) FROM three.t",
            "DETACH DATABASE three",
            "SELECT count(*) FROM three.t",
        ];

        Assert.Equal(_runner.RunSqlite(statements), _runner.RunSatsavi(statements));
    }

    [Fact]
    public void AttachFilenameExpression_IsEvaluated()
    {
        string path = _runner.PathFor("t", "expr");
        using var connection = DbHelper.OpenFile(_runner.PathFor("t", "main"));
        using (var command = connection.CreateCommand("ATTACH DATABASE $file AS e"))
        {
            command.Parameters.AddWithValue("$file", path);
            command.ExecuteNonQuery();
        }
        DbHelper.Exec(connection, "CREATE TABLE e.t(v)");
        DbHelper.Exec(connection, "INSERT INTO e.t VALUES (7)");
        DbHelper.Exec(connection, $"ATTACH DATABASE '{_runner.Directory}/' || 'concat.db' AS c");
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(_runner.Directory, "concat.db")));
        using var direct = DbHelper.OpenFile(path);
        Assert.Equal("7", DbHelper.Scalar(direct, "SELECT v FROM t"));
    }

    private List<string> Normalize(List<string> results, string engine)
    {
        string resolved = SatsaviDB.IO.CanonicalFilePath.Resolve(_runner.Directory) + Path.DirectorySeparatorChar + engine + "-";
        return results.Select(result => result.Replace(resolved, "{dir}")).ToList();
    }
}
