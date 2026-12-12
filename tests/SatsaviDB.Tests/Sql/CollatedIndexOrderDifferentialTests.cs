using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CollatedIndexOrderDifferentialTests : IDisposable
{
    private static readonly string[] CollatedRows =
    {
        "CREATE TABLE c(id INTEGER PRIMARY KEY, n TEXT COLLATE NOCASE, r TEXT COLLATE RTRIM, b TEXT, k INTEGER)",
        "INSERT INTO c VALUES (1,'abc','x ','Abc',1),(2,'ABC','x','abc',2),(3,'Abd','y','ABD',1),(4,NULL,NULL,NULL,2)," +
        "(5,'b','x  ','b',1),(6,'B','z','B',2),(7,'a','',  'a',1),(8,'_a','x\t','_a',2),(9,'Zed','y ','zed',1),(10,'abc ','x','abc ',2)",
    };

    private static readonly string[] CollatedIndexes =
    {
        "CREATE INDEX c_n ON c(n)",
        "CREATE INDEX c_r ON c(r)",
        "CREATE INDEX c_kn ON c(k, n)",
        "CREATE INDEX c_bn ON c(b COLLATE NOCASE)",
        "CREATE INDEX c_nb ON c(n COLLATE BINARY)",
    };

    private readonly SqliteDifferentialPair _pair = new();

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT id FROM c WHERE n = 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n = 'ABC' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n > 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n >= 'ABC' AND n < 'b' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n BETWEEN 'A' AND 'B' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n < 'B' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n IN ('abc', 'ABC', 'zed') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n IS NULL ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r = 'x' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r > 'x' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r IN ('x', 'y  ') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE k = 1 AND n = 'ABD' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE k = 2 AND n > 'a' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n = 'abc' COLLATE BINARY ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n COLLATE BINARY > 'a' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b = 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b > 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b = 'abc' COLLATE NOCASE ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n LIKE 'ab%' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b LIKE 'ab%' ORDER BY id")]
    [InlineData("SELECT lower(n) FROM c ORDER BY n")]
    [InlineData("SELECT lower(n) FROM c WHERE n > 'a' ORDER BY n DESC")]
    [InlineData("SELECT rtrim(r) FROM c ORDER BY r")]
    [InlineData("SELECT n FROM c ORDER BY n COLLATE BINARY, id")]
    [InlineData("SELECT b FROM c ORDER BY b, id")]
    [InlineData("SELECT lower(b) FROM c ORDER BY b COLLATE NOCASE")]
    [InlineData("SELECT k, lower(n) FROM c ORDER BY k, n")]
    [InlineData("SELECT DISTINCT n FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT r FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT b FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT n FROM c ORDER BY n")]
    [InlineData("SELECT DISTINCT r FROM c ORDER BY r DESC")]
    [InlineData("SELECT DISTINCT k, n FROM c ORDER BY k, n")]
    [InlineData("SELECT count(*) FROM (SELECT DISTINCT n FROM c)")]
    [InlineData("SELECT n, count(*) FROM c GROUP BY n ORDER BY 1, 2")]
    [InlineData("SELECT min(n), max(n), min(r), max(r) FROM c")]
    [InlineData("SELECT c1.id, c2.id FROM c c1 JOIN c c2 ON c1.b = c2.n ORDER BY 1, 2")]
    [InlineData("SELECT c1.id, c2.id FROM c c1 JOIN c c2 ON c2.n = c1.b ORDER BY 1, 2")]
    [InlineData("SELECT c1.id, c2.id FROM c c1 JOIN c c2 ON c1.n = c2.n ORDER BY 1, 2")]
    [InlineData("SELECT id FROM c WHERE b IN (SELECT n FROM c WHERE id = 1) ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n IN (SELECT b FROM c WHERE id = 2) ORDER BY id")]
    [InlineData("SELECT id FROM c c1 WHERE EXISTS (SELECT 1 FROM c c2 WHERE c2.n = c1.b AND c2.id <> c1.id) ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE n = 'abc' OR r = 'z' ORDER BY id")]
    [InlineData("SELECT count(*) FROM c WHERE n = 'abc'")]
    [InlineData("SELECT count(*) FROM c WHERE n > 'abc'")]
    public void CollatedIndexes_MatchSqliteRowsWithAndWithoutIndex(string sql)
    {
        _pair.Exec(CollatedRows);
        _pair.AssertSameRows(sql);
        _pair.Exec(CollatedIndexes);
        _pair.AssertSameRows(sql);
        _pair.AssertIntegrityOk();
        _pair.Reopen();
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT id FROM c WHERE n = 'abc'", "c_n")]
    [InlineData("SELECT id FROM c WHERE n > 'abc' AND n < 'b'", "c_n")]
    [InlineData("SELECT id FROM c WHERE r = 'x'", "c_r")]
    [InlineData("SELECT id FROM c WHERE k = 1 AND n = 'ABD'", "c_kn")]
    [InlineData("SELECT n FROM c ORDER BY n", "c_n")]
    [InlineData("EXPLAIN SELECT DISTINCT n FROM c ORDER BY n", "c_n")]
    public void CollatedIndexes_ServeMatchingCollation(string sql, string index)
    {
        _pair.Exec(CollatedRows);
        _pair.Exec("CREATE INDEX c_n ON c(n)", "CREATE INDEX c_r ON c(r)", "CREATE INDEX c_kn ON c(k, n)");
        Assert.Contains(index, Plan(sql), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SELECT id FROM c WHERE n = 'abc' COLLATE BINARY", "c_n")]
    [InlineData("EXPLAIN SELECT DISTINCT n COLLATE BINARY FROM c ORDER BY 1", "c_n")]
    [InlineData("SELECT id FROM c WHERE b = 'abc'", "c_bn")]
    [InlineData("SELECT n FROM c ORDER BY n COLLATE BINARY", "c_n")]
    [InlineData("SELECT id FROM c WHERE n = 'abc'", "c_nb")]
    [InlineData("SELECT n FROM c ORDER BY n", "c_nb")]
    public void CollatedIndexes_AreNotUsedForAnotherCollation(string sql, string index)
    {
        _pair.Exec(CollatedRows);
        _pair.Exec(index == "c_n" ? "CREATE INDEX c_n ON c(n)" : index == "c_bn"
            ? "CREATE INDEX c_bn ON c(b COLLATE NOCASE)"
            : "CREATE INDEX c_nb ON c(n COLLATE BINARY)");
        Assert.DoesNotContain(index, Plan(sql), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UniqueCollatedConstraints_RejectCollationEqualValues()
    {
        using var harness = new SqliteDifferentialHarness();
        SqliteScriptDifferential.AssertSameTranscriptOn(harness,
            "CREATE TABLE u(id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE UNIQUE)",
            "INSERT INTO u VALUES (1, 'abc')",
            "INSERT INTO u VALUES (2, 'ABC')",
            "INSERT INTO u VALUES (3, 'abd')",
            "UPDATE u SET a = 'aBc' WHERE id = 3",
            "UPDATE u SET a = 'ABC' WHERE id = 1",
            "INSERT OR IGNORE INTO u VALUES (4, 'ABD')",
            "INSERT OR REPLACE INTO u VALUES (5, 'ABD')",
            "SELECT id, a FROM u ORDER BY id",
            "CREATE TABLE w(id INTEGER PRIMARY KEY, b TEXT)",
            "CREATE UNIQUE INDEX w_b ON w(b COLLATE NOCASE)",
            "INSERT INTO w VALUES (1, 'x')",
            "INSERT INTO w VALUES (2, 'X')",
            "INSERT INTO w VALUES (3, 'y'), (4, 'Y')",
            "SELECT id, b FROM w ORDER BY id",
            "CREATE TABLE r(id INTEGER PRIMARY KEY, c TEXT COLLATE RTRIM UNIQUE)",
            "INSERT INTO r VALUES (1, 'x')",
            "INSERT INTO r VALUES (2, 'x  ')",
            "SELECT id, c FROM r ORDER BY id",
            "CREATE TABLE d(id INTEGER PRIMARY KEY, e TEXT)",
            "INSERT INTO d VALUES (1, 'q'), (2, 'Q')",
            "CREATE UNIQUE INDEX d_e ON d(e COLLATE NOCASE)",
            "INSERT INTO d VALUES (3, 'q')",
            "PRAGMA integrity_check");
    }

    [Theory]
    [InlineData("SELECT id FROM x WHERE v = 9007199254740993 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v = 9007199254740992 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v = 9007199254740992.0 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v > 9007199254740992 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v >= 9007199254740993 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v < 9007199254740993 AND v > 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v >= 9007199254740992.0 AND v < 9007199254740994 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v IN (9007199254740993, 9007199254740992.0) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v = 9223372036854775807 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v = 9223372036854775807.0 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v >= 9223372036854775807 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v <= -9223372036854775808 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE v < -9223372036854775807 ORDER BY id")]
    [InlineData("SELECT id, v FROM x ORDER BY v, id")]
    [InlineData("SELECT id FROM x WHERE v > 0 ORDER BY v")]
    [InlineData("SELECT id FROM x WHERE v > 0 ORDER BY v DESC")]
    [InlineData("SELECT DISTINCT v FROM x WHERE v > 0 ORDER BY 1")]
    [InlineData("SELECT count(*) FROM (SELECT DISTINCT v FROM x)")]
    [InlineData("SELECT count(*) FROM x WHERE v > 9007199254740992")]
    [InlineData("SELECT min(v), max(v) FROM x WHERE v > 1")]
    public void ExactNumericIndexOrder_MatchesSqlite(string sql)
    {
        _pair.Exec(ExactRows());
        _pair.AssertSameRows(sql);
        _pair.Exec("CREATE INDEX x_v ON x(v)", "REINDEX");
        _pair.AssertSameRows(sql);
        _pair.AssertIntegrityOk();
        _pair.Reopen();
        _pair.AssertSameRows(sql);
    }

    [Fact]
    public void ExactNumericIndexOrder_BoundParametersMatchSqlite()
    {
        _pair.Exec(ExactRows());
        _pair.Exec("CREATE INDEX x_v ON x(v)", "REINDEX");
        var values = new object[]
        {
            9007199254740993L, 9007199254740992L, 9007199254740992.0, 9007199254740994.0,
            long.MaxValue, 9223372036854775807.0, long.MinValue, -9223372036854775808.0, 1L, 1.5,
        };
        foreach (string sql in new[]
        {
            "SELECT id FROM x WHERE v = ?1 ORDER BY id",
            "SELECT id FROM x WHERE v > ?1 ORDER BY id",
            "SELECT id FROM x WHERE v <= ?1 ORDER BY id",
            "SELECT count(*) FROM x WHERE v >= ?1",
        })
        {
            foreach (object value in values)
                _pair.AssertSameRows(sql, value);
        }
    }

    [Theory]
    [InlineData("SELECT id FROM x WHERE v = 9007199254740993")]
    [InlineData("SELECT id FROM x WHERE v > 9007199254740992.0")]
    public void ExactNumericIndexOrder_ServesLargeLiterals(string sql)
    {
        _pair.Exec(ExactRows());
        _pair.Exec("CREATE INDEX x_v ON x(v)");
        Assert.DoesNotContain("x_v", Plan(sql), StringComparison.OrdinalIgnoreCase);
        _pair.Exec("REINDEX");
        Assert.Contains("x_v", Plan(sql), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SELECT id FROM m WHERE v = 12 ORDER BY id")]
    [InlineData("SELECT id FROM m WHERE v = 12")]
    [InlineData("SELECT count(*) FROM m WHERE v = 12")]
    [InlineData("SELECT id FROM m WHERE k = 1 AND v = 12 ORDER BY id")]
    [InlineData("SELECT id FROM m WHERE v IN (12, 13) ORDER BY id")]
    public void MaterializedIndexSeeks_FindRealKeysEqualToIntegerKeys(string sql)
    {
        _pair.Exec(
            "CREATE TABLE m(id INTEGER PRIMARY KEY, k INTEGER, v)",
            "CREATE INDEX m_v ON m(v)",
            "CREATE INDEX m_kv ON m(k, v)",
            "INSERT INTO m VALUES (1, 1, 12.0), (2, 1, 12), (3, 1, 12.0), (4, 2, 13), (5, 1, 13.0)");
        _pair.AssertSameRows(sql);
        _pair.AssertIntegrityOk();
        _pair.AssertSameRows(sql);
        _pair.Exec("ANALYZE");
        _pair.AssertSameRows(sql);
    }

    private static string[] ExactRows() => new[]
    {
        "CREATE TABLE x(id INTEGER PRIMARY KEY, v)",
        "INSERT INTO x VALUES (1, 9007199254740992), (2, 9007199254740993), (3, 9007199254740992.0), " +
        "(4, 9007199254740994.0), (5, 9007199254740995), (6, 9223372036854775807), (7, 9223372036854775807.0), " +
        "(8, -9223372036854775808), (9, -9223372036854775808.0), (10, 1), (11, 1.5), (12, NULL), (13, 'text'), " +
        "(14, 9007199254740991.0), (15, -9007199254740993), (16, -9007199254740992.0), (17, 9223372036854775806)",
    };

    private string Plan(string sql)
        => sql.StartsWith("EXPLAIN ", StringComparison.Ordinal)
            ? string.Join(" | ", DbHelper.Column(_pair.Satsavi, sql, col: 5))
            : string.Join(" | ", DbHelper.Column(_pair.Satsavi, "EXPLAIN QUERY PLAN " + sql, col: 3));
}
