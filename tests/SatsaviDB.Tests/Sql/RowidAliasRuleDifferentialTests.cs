using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RowidAliasRuleDifferentialTests
{
    public static IEnumerable<object[]> Declarations() =>
    [
        ["x INTEGER PRIMARY KEY"],
        ["x integer primary key"],
        ["x \"INTEGER\" PRIMARY KEY"],
        ["x INTEGER PRIMARY KEY ASC"],
        ["x INTEGER NOT NULL PRIMARY KEY"],
        ["x INTEGER CONSTRAINT pk PRIMARY KEY"],
        ["x INTEGER PRIMARY KEY AUTOINCREMENT"],
        ["x INT PRIMARY KEY"],
        ["x BIGINT PRIMARY KEY"],
        ["x INT8 PRIMARY KEY"],
        ["x INTEGER(10) PRIMARY KEY"],
        ["x UNSIGNED BIG INT PRIMARY KEY"],
        ["x INTEGER PRIMARY KEY DESC"],
        ["x PRIMARY KEY"],
        ["x INTEGER, PRIMARY KEY(x)"],
        ["x INTEGER, PRIMARY KEY(x DESC)"],
        ["x INT, PRIMARY KEY(x)"],
        ["x INTEGER, y, PRIMARY KEY(x, y)"],
        ["x INT PRIMARY KEY AUTOINCREMENT"],
        ["x INTEGER PRIMARY KEY DESC AUTOINCREMENT"],
    ];

    [Theory]
    [MemberData(nameof(Declarations))]
    public void OnlyIntegerPrimaryKeyIsTheRowidAlias(string declaration)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            $"CREATE TABLE a({declaration})",
            "INSERT INTO a(x) VALUES(5)",
            "INSERT INTO a(x) VALUES('abc')",
            "INSERT INTO a(x) VALUES(NULL)",
            "SELECT rowid, x, typeof(x) FROM a ORDER BY rowid",
            "SELECT x FROM a WHERE x = 5",
            "UPDATE a SET x = 9 WHERE x = 5",
            "SELECT rowid, x FROM a ORDER BY rowid");
    }

    [Fact]
    public void NonAliasIntPrimaryKey_IsAUniqueKeyBesideTheRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INT PRIMARY KEY, b)",
            "CREATE INDEX tb ON t(b)",
            "INSERT INTO t VALUES(30, 1), (10, 1), (20, 2), (5, 3)",
            "SELECT rowid, a, b FROM t ORDER BY rowid",
            "SELECT a FROM t WHERE b IN (1, 2) ORDER BY b, a",
            "SELECT a FROM t WHERE a > 9 ORDER BY a",
            "SELECT a FROM t WHERE rowid = 2",
            "INSERT INTO t VALUES(10, 9)",
            "INSERT INTO t VALUES(NULL, 9), (NULL, 10)",
            "INSERT INTO t VALUES(20, 0) ON CONFLICT(a) DO UPDATE SET b = 99",
            "UPDATE t SET a = 31 WHERE a = 30",
            "UPDATE t SET a = 20 WHERE a = 31",
            "SELECT rowid, a, b FROM t ORDER BY rowid",
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE c(pa REFERENCES t(a), x)",
            "INSERT INTO c VALUES(20, 'ok')",
            "INSERT INTO c VALUES(21, 'bad')",
            "SELECT t.a, c.x FROM t JOIN c ON c.pa = t.a",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void IntegerPrimaryKeyTableConstraint_IsTheRowidAlias()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE k(x INTEGER, y, PRIMARY KEY(x))",
            "INSERT INTO k VALUES(7, 'a'), (NULL, 'b')",
            "INSERT INTO k VALUES(7, 'c')",
            "SELECT rowid, x, y FROM k ORDER BY x",
            "UPDATE k SET x = 70 WHERE x = 7",
            "SELECT rowid, x, y FROM k WHERE x = 70",
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE kc(kx REFERENCES k(x))",
            "INSERT INTO kc VALUES(70)",
            "INSERT INTO kc VALUES(71)");
    }
}
