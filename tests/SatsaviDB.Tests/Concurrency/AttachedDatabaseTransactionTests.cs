using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedDatabaseTransactionTests : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    public void Dispose() => _runner.Dispose();

    private static readonly string[] Reopened =
    [
        "ATTACH DATABASE '{dir}aux.db' AS aux",
        "SELECT group_concat(v, ',') FROM (SELECT v FROM main.m ORDER BY rowid)",
        "SELECT group_concat(v, ',') FROM (SELECT v FROM aux.a ORDER BY rowid)",
    ];

    public static TheoryData<string> Scripts => new()
    {
        "INSERT INTO aux.a VALUES('auto')",
        "BEGIN;INSERT INTO aux.a VALUES('tx');INSERT INTO main.m VALUES('tx');COMMIT",
        "BEGIN;INSERT INTO aux.a VALUES('gone');INSERT INTO main.m VALUES('gone');ROLLBACK",
        "BEGIN IMMEDIATE;INSERT INTO aux.a VALUES('imm');COMMIT",
        "BEGIN;INSERT INTO aux.a VALUES('keep');SAVEPOINT s;INSERT INTO aux.a VALUES('undo');INSERT INTO main.m VALUES('undo');ROLLBACK TO s;INSERT INTO aux.a VALUES('after');RELEASE s;COMMIT",
        "BEGIN;INSERT INTO aux.a VALUES('ok');INSERT INTO aux.a VALUES('bad'),(NULL);INSERT INTO main.m VALUES('ok');COMMIT",
        "INSERT INTO aux.a VALUES('one'),(NULL)",
        "BEGIN;INSERT INTO aux.a VALUES('x');DELETE FROM aux.a WHERE v='base';UPDATE aux.a SET v=v||'!';COMMIT",
        "BEGIN;SAVEPOINT a;INSERT INTO aux.a VALUES('a');SAVEPOINT b;INSERT INTO aux.a VALUES('b');ROLLBACK TO a;INSERT INTO aux.a VALUES('c');COMMIT",
        "BEGIN;INSERT INTO main.m VALUES('first');SAVEPOINT a;INSERT INTO aux.a VALUES('late');ROLLBACK TO a;COMMIT",
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public void AttachedWrites_CommitAndRollBackWithMainLikeSqlite(string script)
    {
        string[] statements =
        [
            "CREATE TABLE m(v)",
            "INSERT INTO m VALUES('base')",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE TABLE aux.a(v NOT NULL)",
            "INSERT INTO aux.a VALUES('base')",
            .. script.Split(';'),
            "SELECT group_concat(v, ',') FROM (SELECT v FROM aux.a ORDER BY rowid)",
        ];

        List<string> expected = _runner.RunSqlite(statements);
        List<string> actual = _runner.RunSatsavi(statements);
        Assert.Equal(expected, actual);

        Assert.Equal(_runner.RunSqlite(Reopened), _runner.RunSatsavi(Reopened));

        using var direct = new SatsaviConnection(_runner.PathFor("t", "aux"));
        direct.Open();
        Assert.Equal(expected[^1], DbHelper.Scalar(direct, "SELECT group_concat(v, ',') FROM (SELECT v FROM a ORDER BY rowid)") ?? "");
        Assert.Equal("ok", DbHelper.Scalar(direct, "PRAGMA integrity_check"));
    }

    [Fact]
    public void UncommittedAttachedWrites_AreInvisibleToOtherConnectionsUntilCommit()
    {
        string mainPath = _runner.PathFor("t", "main");
        string auxPath = _runner.PathFor("t", "aux");
        using var writer = DbHelper.OpenFile(mainPath);
        DbHelper.Exec(writer, $"ATTACH DATABASE '{auxPath}' AS aux");
        DbHelper.Exec(writer, "CREATE TABLE aux.a(v)");
        using var reader = DbHelper.OpenFile(auxPath);
        reader.BusyTimeout = 0;

        DbHelper.Exec(writer, "BEGIN");
        DbHelper.Exec(writer, "INSERT INTO aux.a VALUES (1)");
        Assert.Equal("0", DbHelper.Scalar(reader, "SELECT count(*) FROM a"));
        DbHelper.Exec(writer, "COMMIT");

        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT count(*) FROM a"));
        DbHelper.Exec(writer, "INSERT INTO aux.a VALUES (2)");
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM a"));
    }

    [Fact]
    public async Task ConcurrentWritersThroughAttach_DoNotLoseUpdates()
    {
        string mainA = _runner.PathFor("t", "main-a");
        string mainB = _runner.PathFor("t", "main-b");
        string auxPath = _runner.PathFor("t", "aux");
        using (var setup = DbHelper.OpenFile(auxPath))
        {
            DbHelper.Exec(setup, "CREATE TABLE counter(id INTEGER PRIMARY KEY, n INTEGER)");
            DbHelper.Exec(setup, "INSERT INTO counter VALUES (1, 0)");
        }

        const int iterations = 50;
        void Work(string mainPath)
        {
            using var connection = DbHelper.OpenFile(mainPath);
            connection.BusyTimeout = 10_000;
            DbHelper.Exec(connection, $"ATTACH DATABASE '{auxPath}' AS aux");
            for (int i = 0; i < iterations; i++)
            {
                if (i % 2 == 0)
                {
                    DbHelper.Exec(connection, "UPDATE aux.counter SET n = n + 1 WHERE id = 1");
                    continue;
                }
                DbHelper.Exec(connection, "BEGIN IMMEDIATE");
                DbHelper.Exec(connection, "UPDATE aux.counter SET n = n + 1 WHERE id = 1");
                DbHelper.Exec(connection, "COMMIT");
            }
        }

        Task first = Task.Run(() => Work(mainA));
        Task second = Task.Run(() => Work(mainB));
        await Task.WhenAll(first, second);

        using var check = DbHelper.OpenFile(auxPath);
        Assert.Equal((2 * iterations).ToString(), DbHelper.Scalar(check, "SELECT n FROM counter WHERE id = 1"));
        Assert.Equal("ok", DbHelper.Scalar(check, "PRAGMA integrity_check"));
    }

    [Fact]
    public void CommitWritingTwoRollbackJournalFiles_UsesSuperJournalAndRemovesIt()
    {
        string mainPath = _runner.PathFor("t", "main");
        string auxPath = _runner.PathFor("t", "aux");
        using var connection = DbHelper.OpenFile(mainPath);
        DbHelper.Exec(connection, "CREATE TABLE m(v)");
        DbHelper.Exec(connection, $"ATTACH DATABASE '{auxPath}' AS aux");
        DbHelper.Exec(connection, "CREATE TABLE aux.a(v)");

        bool superJournalSeen = false;
        SatsaviDB.Storage.PagerCrashInjection.Configure(point =>
        {
            if (point == SatsaviDB.Storage.PagerCrashPoint.AfterSuperJournalSync)
                superJournalSeen = System.IO.Directory.GetFiles(_runner.Directory, "t-main.db-mj*").Length == 1;
            return false;
        });
        try
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO m VALUES (1)");
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES (1)");
            DbHelper.Exec(connection, "COMMIT");
        }
        finally
        {
            SatsaviDB.Storage.PagerCrashInjection.Clear();
        }

        Assert.True(superJournalSeen);
        Assert.Empty(System.IO.Directory.GetFiles(_runner.Directory, "*-mj*"));
        Assert.Empty(System.IO.Directory.GetFiles(_runner.Directory, "*-journal"));
    }

    [Fact]
    public void DetachWhileAttachedDatabaseIsInTransaction_FailsLikeSqlite()
    {
        string[] statements =
        [
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE TABLE aux.a(v)",
            "BEGIN",
            "SELECT count(*) FROM aux.a",
            "DETACH DATABASE aux",
            "COMMIT",
            "BEGIN",
            "DETACH DATABASE aux",
            "COMMIT",
            "SELECT count(*) FROM aux.a",
        ];

        Assert.Equal(_runner.RunSqlite(statements), _runner.RunSatsavi(statements));
    }
}
