using Xunit;

namespace SatsaviDB.Tests;

public sealed class GeneratedColumnConstraintDifferentialTests
{
    [Fact]
    public void ConstraintsOnGeneratedColumns_AreEnforced()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE g(a INTEGER, b INTEGER, s INTEGER GENERATED ALWAYS AS (a + b) STORED, " +
            "v INTEGER AS (a * 2) NOT NULL, c TEXT AS (b || 'x') VIRTUAL CHECK (length(c) < 4), u INTEGER AS (a - b) UNIQUE)",
            "INSERT INTO g(a, b) VALUES(1, 2)",
            "INSERT INTO g(a, b) VALUES(NULL, 2)",
            "INSERT INTO g(a, b) VALUES(3, 100)",
            "INSERT INTO g(a, b) VALUES(4, 3)",
            "INSERT INTO g(a, b) VALUES(5, 4)",
            "INSERT OR IGNORE INTO g(a, b) VALUES(5, 4)",
            "INSERT OR IGNORE INTO g(a, b) VALUES(NULL, 4)",
            "SELECT * FROM g ORDER BY a",
            "UPDATE g SET b = 10 WHERE a = 1",
            "UPDATE g SET b = 100 WHERE a = 1",
            "UPDATE g SET a = NULL WHERE a = 4",
            "UPDATE g SET a = 1, b = 2 WHERE a = 4",
            "SELECT * FROM g ORDER BY a",
            "SELECT a FROM g WHERE u = -9",
            "DELETE FROM g WHERE a = 1",
            "INSERT INTO g(a, b) VALUES(7, 16)",
            "SELECT * FROM g ORDER BY a",
            "PRAGMA integrity_check",
            "CREATE TABLE s(a INT, b INT AS (a * 2) STORED NOT NULL)",
            "INSERT INTO s(a) VALUES(NULL)",
            "INSERT OR REPLACE INTO s(a) VALUES(NULL)",
            "INSERT OR IGNORE INTO s(a) VALUES(NULL)",
            "SELECT count(*) FROM s");
    }

    [Fact]
    public void StoredAndIndexedGeneratedColumns_FollowEveryWrite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE h(id INTEGER PRIMARY KEY, x, y AS (x * 10) STORED, z AS (y + id))",
            "CREATE INDEX hy ON h(y)",
            "CREATE INDEX hz ON h(z)",
            "INSERT INTO h(id, x) VALUES(1, 2), (2, 3)",
            "UPDATE h SET x = x + 1",
            "SELECT * FROM h ORDER BY id",
            "UPDATE h SET id = id + 10 WHERE id = 1",
            "INSERT INTO h(id, x) VALUES(2, 9) ON CONFLICT(id) DO UPDATE SET x = excluded.x",
            "SELECT * FROM h ORDER BY id",
            "REPLACE INTO h(id, x) VALUES(2, 7)",
            "UPDATE h SET x = 100 WHERE id = 2",
            "SELECT id FROM h WHERE y = 1000",
            "SELECT id FROM h WHERE z = 1002",
            "SELECT id FROM h WHERE z = 41",
            "PRAGMA integrity_check",
            "DELETE FROM h WHERE y = 1000",
            "PRAGMA integrity_check",
            "SELECT * FROM h ORDER BY id",
            "CREATE TABLE q(id INTEGER PRIMARY KEY, g AS (id * 2) STORED, h AS (g + 1), x TEXT, y AS (x || 'z') STORED)",
            "INSERT INTO q(id, x) VALUES(NULL, '5')",
            "INSERT INTO q(x) VALUES(7)",
            "SELECT id, g, h, x, y, typeof(y) FROM q ORDER BY id",
            "CREATE TABLE r(a, b AS (c + 1), c AS (a * 2))",
            "INSERT INTO r(a) VALUES(3)",
            "SELECT * FROM r");
    }

    [Fact]
    public void TableInfo_HidesGeneratedColumnsAndTableXinfoReportsThem()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(a, b int, c AS (a + 1), d TEXT, e INTEGER AS (b * 2) STORED, PRIMARY KEY(b, a))",
            "PRAGMA table_info(p)",
            "PRAGMA table_xinfo(p)",
            "CREATE TABLE p2(id integer PRIMARY KEY, x real, y blob, z any)",
            "PRAGMA table_info(p2)",
            "PRAGMA table_xinfo(p2)");
    }
}
