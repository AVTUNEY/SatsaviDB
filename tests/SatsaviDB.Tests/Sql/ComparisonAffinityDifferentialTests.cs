using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ComparisonAffinityDifferentialTests : IDisposable
{
    private static readonly string[] Indexes =
    {
        "CREATE INDEX x_t ON x(t)",
        "CREATE INDEX x_i ON x(i)",
        "CREATE INDEX x_r ON x(r)",
        "CREATE INDEX x_n ON x(n)",
        "CREATE INDEX x_u ON x(u)",
        "CREATE INDEX x_b ON x(b)",
        "CREATE INDEX x_ti ON x(t, i)",
    };

    private readonly SqliteDifferentialPair _pair = new();

    public ComparisonAffinityDifferentialTests()
    {
        _pair.Exec(
            "CREATE TABLE x(id INTEGER PRIMARY KEY, t TEXT, i INTEGER, r REAL, n NUMERIC, b BLOB, u)",
            "INSERT INTO x VALUES (1, '1', 1, 1.0, 1, x'31', '1')",
            "INSERT INTO x VALUES (2, '2', 2, 2.5, '2', '2', 2)",
            "INSERT INTO x VALUES (3, '01', 3, 3, 3, 'abc', '3.0')",
            "INSERT INTO x VALUES (4, 'abc', 4, 4, 4, 4, 'abc')",
            "INSERT INTO x VALUES (5, NULL, NULL, NULL, NULL, NULL, NULL)",
            "CREATE TABLE y(k TEXT, v INTEGER)",
            "INSERT INTO y VALUES ('1', 10), ('01', 11), ('2', 20), ('x', 30)");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT id FROM x WHERE t = 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t = 1.0 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t > 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE 1 < t ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i = '1' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i = '1.0' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i = ' 2 ' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i < '3' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i >= '2' AND i < '4' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE r = '2.5' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE n = '2' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE u = 2 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE u = '2' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE b = 4 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE b = '4' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE id = '2' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE id = '2abc' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE rowid = '2' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t = 1 AND i = '1' ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t IN (1, 2) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t IN (1, 2, 3, 4, 5) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t NOT IN (1, 2, 3, 4, 5) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i IN ('1', '2') ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i IN ('1', '2', '3', '4', '5') ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE u IN (1, 2, 3, 4, 5) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE 1 IN (t) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t BETWEEN 1 AND 2 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i BETWEEN '2' AND '3' ORDER BY id")]
    [InlineData("SELECT id, t = 1, i = '1', u = 1, t = i, t IS 1, i IS NOT '1' FROM x ORDER BY id")]
    [InlineData("SELECT id, CASE t WHEN 1 THEN 'one' ELSE 'other' END, CASE i WHEN '2' THEN 'two' END FROM x ORDER BY id")]
    [InlineData("SELECT a.id, b.id FROM x a JOIN x b ON a.t = b.i ORDER BY 1, 2")]
    [InlineData("SELECT a.id, b.id FROM x a JOIN x b ON a.u = b.i ORDER BY 1, 2")]
    [InlineData("SELECT a.id, b.id FROM x a JOIN x b ON a.t = b.u ORDER BY 1, 2")]
    [InlineData("SELECT a.id, y.v FROM x a JOIN y ON y.k = a.i ORDER BY 1, 2")]
    [InlineData("SELECT a.id, y.v FROM x a LEFT JOIN y ON a.i = y.k ORDER BY 1, 2")]
    [InlineData("SELECT id FROM x WHERE t IN (SELECT i FROM x) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i IN (SELECT t FROM x) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE 1 IN (SELECT t FROM x) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i NOT IN (SELECT k FROM y) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t = (SELECT i FROM x WHERE id = 1) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE (SELECT t FROM x WHERE id = 1) = 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE CAST(i AS TEXT) = 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE +t = 1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t = 1 COLLATE NOCASE ORDER BY id")]
    [InlineData("SELECT id FROM (SELECT id, t FROM x) WHERE t = 1 ORDER BY id")]
    [InlineData("SELECT id FROM (SELECT id, i AS c FROM x) WHERE c = '1' ORDER BY id")]
    [InlineData("SELECT id FROM (SELECT id, i + 0 AS c FROM x) WHERE c = '1' ORDER BY id")]
    [InlineData("WITH c AS (SELECT id, t FROM x) SELECT id FROM c WHERE t = 2 ORDER BY id")]
    [InlineData("SELECT id FROM x o WHERE EXISTS (SELECT 1 FROM x p WHERE p.t = o.i AND p.id = o.id) ORDER BY id")]
    [InlineData("SELECT id, (SELECT v FROM y WHERE y.k = x.i) FROM x ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM y WHERE y.k = x.i) FROM x ORDER BY id")]
    [InlineData("SELECT count(*) FROM x WHERE t = 1")]
    [InlineData("SELECT count(*) FROM x WHERE i = '1'")]
    [InlineData("SELECT count(*) FROM x WHERE i >= '2' AND i < '4'")]
    [InlineData("SELECT t FROM x WHERE t > 1 ORDER BY t")]
    [InlineData("SELECT i FROM x WHERE i IN ('1', '3') ORDER BY i")]
    [InlineData("SELECT DISTINCT t FROM x WHERE t IN (1, 2) ORDER BY t")]
    [InlineData("SELECT t, count(*) FROM x WHERE t = 2 GROUP BY t")]
    [InlineData("SELECT 1 = '1', '1' = 1, 1 = 1.0, '1' IN (1), 1 IN ('1')")]
    public void ComparisonsApplyColumnAffinity_WithAndWithoutIndexes(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec(Indexes);
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT id FROM x WHERE t = ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i = ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i > ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE id = ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE id > ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t > ?1 ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE i IN (?1, 3) ORDER BY id")]
    [InlineData("SELECT id FROM x WHERE t IN (?1) ORDER BY id")]
    [InlineData("SELECT count(*) FROM x WHERE i = ?1")]
    public void ParametersTakeTheColumnAffinity_WithAndWithoutIndexes(string sql)
    {
        object?[] values = { 1L, "1", 2.0, "2.0", "abc", null };
        foreach (var value in values)
            _pair.AssertSameRows(sql, value);
        _pair.Exec(Indexes);
        foreach (var value in values)
            _pair.AssertSameRows(sql, value);
    }

    [Theory]
    [InlineData("SELECT id FROM r WHERE id > -1.5")]
    [InlineData("SELECT id FROM r WHERE id >= -1.5")]
    [InlineData("SELECT id FROM r WHERE id < -0.5")]
    [InlineData("SELECT id FROM r WHERE id <= -0.5")]
    [InlineData("SELECT id FROM r WHERE id > 'abc'")]
    [InlineData("SELECT id FROM r WHERE id < 'abc'")]
    [InlineData("SELECT id FROM r WHERE id > 1e30")]
    [InlineData("SELECT id FROM r WHERE id < -1e30")]
    [InlineData("SELECT id FROM r WHERE id > -1e30 AND id < 1e30")]
    [InlineData("SELECT id FROM r WHERE id > '0' AND id <= '1.5'")]
    [InlineData("SELECT id FROM r WHERE id BETWEEN -1.5 AND 1.5")]
    [InlineData("SELECT id FROM r WHERE id > x'00'")]
    [InlineData("SELECT id FROM r WHERE id < x'00'")]
    [InlineData("SELECT id FROM r WHERE id = '1abc'")]
    [InlineData("SELECT id FROM r WHERE id = ' 1 '")]
    [InlineData("SELECT id FROM r WHERE id = 1.0")]
    public void RowidSeeksWithNonIntegerKeys_MatchSqlite(string sql)
    {
        _pair.Exec("CREATE TABLE r(id INTEGER PRIMARY KEY, t TEXT)", "INSERT INTO r VALUES (-2, 'a'), (-1, 'b'), (0, 'c'), (1, 'd'), (2, 'e')");
        _pair.AssertSameRows(sql);
    }

    [Fact]
    public void UpdateAndDeleteWhere_ApplyColumnAffinity()
    {
        _pair.Exec(Indexes);
        _pair.Exec(
            "UPDATE x SET b = 'hit' WHERE t = 2",
            "UPDATE x SET u = 'hit' WHERE i = '3'",
            "DELETE FROM x WHERE t = 1");
        _pair.AssertSameRows("SELECT id, b, u FROM x ORDER BY id");
        _pair.AssertIntegrityOk();
    }

    [Fact]
    public void IndexedAndScannedPaths_AgreeOnAffinityConversions()
    {
        var queries = new List<string>
        {
            "SELECT id FROM x WHERE t = 1 ORDER BY id",
            "SELECT id FROM x WHERE i = '1' ORDER BY id",
            "SELECT id FROM x WHERE t IN (1, 2) ORDER BY id",
            "SELECT a.id, y.v FROM x a JOIN y ON y.k = a.i ORDER BY 1, 2",
        };
        var scanned = new List<List<string[]>>();
        foreach (string sql in queries)
            scanned.Add(_pair.QuerySatsavi(sql));
        _pair.Exec(Indexes);
        _pair.Exec("CREATE INDEX y_k ON y(k)");
        for (int i = 0; i < queries.Count; i++)
        {
            Assert.True(SqliteDifferentialPair.RowsEqual(scanned[i], _pair.QuerySatsavi(queries[i])), queries[i]);
            _pair.AssertSameRows(queries[i]);
        }
    }
}
