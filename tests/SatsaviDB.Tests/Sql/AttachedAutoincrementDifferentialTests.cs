using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedAutoincrementDifferentialTests : IDisposable
{
    private readonly AttachedDatabaseFeatureScript _script = new();

    public void Dispose() => _script.Dispose();

    private void AssertSame(string main, params string[] statements)
        => _script.AssertSame(main, statements);

    [Fact]
    public void AttachedAutoincrement_KeepsItsSequenceInTheAttachedFile()
    {
        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE TABLE aux.a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM aux.{master} ORDER BY name)",
            "SELECT count(*) FROM main.{master}",
            "INSERT INTO aux.a(v) VALUES('x'), ('y'), ('z')",
            "DELETE FROM aux.a WHERE id = 3",
            "INSERT INTO aux.a(v) VALUES('w')",
            "INSERT INTO a(v) VALUES('unqualified')",
            "SELECT id, v FROM aux.a ORDER BY id",
            "SELECT name, seq FROM aux.{sequence}",
            "SELECT name, seq FROM {sequence}",
            "CREATE TABLE a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO main.a VALUES(100, 'main')",
            "INSERT INTO main.a(v) VALUES('main2')",
            "SELECT name, seq FROM main.{sequence}",
            "SELECT name, seq FROM aux.{sequence}",
            "BEGIN",
            "INSERT INTO aux.a(v) VALUES('rolled back')",
            "ROLLBACK",
            "INSERT INTO aux.a(v) VALUES('after rollback')",
            "INSERT INTO aux.a VALUES(20, 'dup'), (20, 'dup')",
            "SELECT name, seq FROM aux.{sequence}",
            "CREATE TABLE aux.b(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO aux.b(v) SELECT v FROM aux.a",
            "ALTER TABLE aux.b RENAME TO c",
            "SELECT name, seq FROM aux.{sequence} ORDER BY name",
            "DROP TABLE aux.{sequence}",
            "DROP TABLE aux.a",
            "SELECT name, seq FROM aux.{sequence} ORDER BY name",
            "SELECT name, seq FROM main.{sequence} ORDER BY name",
            "DETACH DATABASE aux",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "INSERT INTO aux.c(v) VALUES('reattached')",
            "SELECT id, v FROM aux.c ORDER BY id",
            "SELECT name, seq FROM aux.{sequence} ORDER BY name");

        AssertSame("aux",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM {master} ORDER BY name)",
            "INSERT INTO c(v) VALUES('direct')",
            "SELECT id, v FROM c ORDER BY id",
            "SELECT name, seq FROM {sequence}",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void AttachedAutoincrement_SequenceIsCreatedPerDatabase()
    {
        AssertSame("main",
            "ATTACH DATABASE '{dir}one.db' AS one",
            "ATTACH DATABASE ':memory:' AS mem",
            "CREATE TABLE mem.m(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "CREATE TABLE one.o(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO mem.m(v) VALUES(1), (2)",
            "INSERT INTO one.o VALUES(7, 'seven')",
            "BEGIN",
            "INSERT INTO mem.m(v) VALUES(3)",
            "INSERT INTO one.o(v) VALUES('eight')",
            "INSERT INTO main.{sequence} VALUES('x', 1)",
            "COMMIT",
            "SELECT name, seq FROM mem.{sequence}",
            "SELECT name, seq FROM one.{sequence}",
            "SELECT count(*) FROM main.{master}",
            "SELECT count(*) FROM main.{master} WHERE name = '{sequence}'");
    }

    [Fact]
    public void TempAutoincrement_KeepsItsSequenceInTemp()
    {
        AssertSame("main",
            "CREATE TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO t(v) VALUES('main')",
            "CREATE TEMP TABLE t(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "CREATE TEMP TABLE u(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM {temp_master} ORDER BY name)",
            "INSERT INTO t(v) VALUES('temp1'), ('temp2')",
            "INSERT INTO u VALUES(50, 'u')",
            "DELETE FROM temp.t WHERE id = 2",
            "INSERT INTO t(v) VALUES('temp3')",
            "SELECT id, v FROM temp.t ORDER BY id",
            "SELECT name, seq FROM temp.{sequence} ORDER BY name",
            "SELECT name, seq FROM main.{sequence} ORDER BY name",
            "SELECT name, seq FROM {sequence} ORDER BY name",
            "DROP TABLE temp.{sequence}",
            "DROP TABLE temp.t",
            "SELECT name, seq FROM temp.{sequence} ORDER BY name");

        AssertSame("main",
            "SELECT name, seq FROM {sequence} ORDER BY name",
            "SELECT count(*) FROM {temp_master}");
    }
}
