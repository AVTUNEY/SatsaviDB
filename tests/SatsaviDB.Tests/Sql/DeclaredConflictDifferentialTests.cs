using Xunit;

namespace SatsaviDB.Tests;

public sealed class DeclaredConflictDifferentialTests
{
    [Theory]
    [InlineData("a UNIQUE ON CONFLICT REPLACE, b")]
    [InlineData("a UNIQUE ON CONFLICT IGNORE, b")]
    [InlineData("a UNIQUE ON CONFLICT FAIL, b")]
    [InlineData("a UNIQUE ON CONFLICT ABORT, b")]
    [InlineData("a UNIQUE ON CONFLICT ROLLBACK, b")]
    [InlineData("a NOT NULL ON CONFLICT IGNORE, b")]
    [InlineData("a NOT NULL ON CONFLICT REPLACE DEFAULT 7, b")]
    [InlineData("a NOT NULL ON CONFLICT REPLACE, b")]
    [InlineData("a NOT NULL ON CONFLICT FAIL, b")]
    [InlineData("a PRIMARY KEY ON CONFLICT REPLACE, b")]
    [InlineData("a INTEGER PRIMARY KEY ON CONFLICT REPLACE, b")]
    [InlineData("a INTEGER PRIMARY KEY ON CONFLICT IGNORE, b UNIQUE")]
    [InlineData("a INTEGER, b, PRIMARY KEY(a) ON CONFLICT REPLACE, UNIQUE(b)")]
    [InlineData("a, b, UNIQUE(a) ON CONFLICT REPLACE")]
    [InlineData("a, b, PRIMARY KEY(a) ON CONFLICT IGNORE")]
    [InlineData("a UNIQUE ON CONFLICT REPLACE, b UNIQUE ON CONFLICT IGNORE")]
    [InlineData("a UNIQUE ON CONFLICT IGNORE, b UNIQUE")]
    [InlineData("a UNIQUE, b UNIQUE ON CONFLICT REPLACE")]
    [InlineData("a UNIQUE, b UNIQUE")]
    [InlineData("a, b UNIQUE, PRIMARY KEY(a)")]
    [InlineData("a TEXT NULL, b INT NULL ON CONFLICT FAIL")]
    [InlineData("a INT NULL DEFAULT 3 UNIQUE, b")]
    [InlineData("a UNIQUE ON CONFLICT REPLACE, b, UNIQUE(a) ON CONFLICT FAIL")]
    [InlineData("a UNIQUE ON CONFLICT REPLACE, b, UNIQUE(a)")]
    [InlineData("a, b, CHECK(a < 9) ON CONFLICT IGNORE")]
    public void ConflictRuleOfAConstraint_AppliesUnlessTheStatementHasItsOwn(string columns)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            $"CREATE TABLE t({columns})",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER removed AFTER DELETE ON t BEGIN INSERT INTO log VALUES (old.a); END",
            "PRAGMA recursive_triggers = 1",
            "INSERT INTO t VALUES (1, 1), (2, 2), (3, 3)",
            "INSERT INTO t VALUES (4, 4), (1, 2), (5, 5)",
            "SELECT * FROM t ORDER BY a, b",
            "INSERT INTO t VALUES (NULL, 6), (7, 7)",
            "SELECT * FROM t ORDER BY a, b",
            "INSERT OR IGNORE INTO t VALUES (2, 8), (8, 8)",
            "INSERT OR REPLACE INTO t VALUES (2, 9)",
            "INSERT OR ABORT INTO t VALUES (2, 9)",
            "SELECT * FROM t ORDER BY a, b",
            "BEGIN",
            "INSERT INTO t VALUES (11, 11)",
            "INSERT INTO t VALUES (12, 12), (11, 2)",
            "SELECT * FROM t ORDER BY a, b",
            "COMMIT",
            "UPDATE t SET a = 3 WHERE b = 9",
            "UPDATE t SET b = 3 WHERE a = 3",
            "UPDATE t SET a = NULL WHERE b = 8",
            "SELECT * FROM t ORDER BY a, b",
            "SELECT x FROM log ORDER BY x",
            "PRAGMA integrity_check");
    }

    [Theory]
    [InlineData("INSERT INTO t VALUES (NULL, 1)")]
    [InlineData("INSERT OR IGNORE INTO t VALUES (NULL, 1), (5, 5)")]
    [InlineData("INSERT OR REPLACE INTO t VALUES (NULL, 1)")]
    [InlineData("INSERT INTO t(b) VALUES (1)")]
    [InlineData("INSERT INTO t VALUES (1, 4) ON CONFLICT(id) DO UPDATE SET b = excluded.b + 1")]
    [InlineData("UPDATE t SET id = NULL")]
    [InlineData("UPDATE OR IGNORE t SET id = NULL")]
    public void IntegerKeyOfATableWithoutRowid_IsNeverInvented(string statement)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, b) WITHOUT ROWID",
            "INSERT INTO t VALUES (1, 2)",
            statement,
            "SELECT * FROM t ORDER BY id");
    }
}
