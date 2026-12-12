using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CorrelatedSubqueryDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public CorrelatedSubqueryDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, v, z)",
            "INSERT INTO t VALUES (1, 1, 'b', 1), (2, NULL, 'A', 0), (3, 3, 'a', 5), (4, NULL, 'B', 6), (5, 0, NULL, 7)",
            "CREATE TABLE u(id, v)",
            "INSERT INTO u VALUES (1, 'x'), (1, 'y'), (3, 'z'), (0, 'w')",
            "CREATE TABLE k(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO k VALUES (1, 'x'), (3, 'z'), (0, 'w'), (2, NULL)",
            "CREATE TABLE i(id, v)",
            "INSERT INTO i VALUES (1, 4), (1, 5), (3, 6), (0, NULL)",
            "CREATE INDEX i_id ON i(id)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("LIMIT 0")]
    [InlineData("LIMIT 1 - 1")]
    [InlineData("LIMIT (SELECT 0)")]
    [InlineData("LIMIT 1 OFFSET 1")]
    [InlineData("LIMIT 1 OFFSET 0")]
    [InlineData("LIMIT 5")]
    [InlineData("LIMIT -1")]
    [InlineData("LIMIT -1 OFFSET 1")]
    [InlineData("ORDER BY v")]
    [InlineData("ORDER BY v DESC LIMIT 1")]
    [InlineData("ORDER BY v DESC LIMIT 1 OFFSET 1")]
    [InlineData("GROUP BY id")]
    [InlineData("GROUP BY id HAVING count(*) > 1")]
    public void LookupSubqueryClauses_MatchSqlite(string clause)
    {
        foreach (string table in new[] { "u", "k", "i" })
        {
            _db.AssertSameRows($"SELECT id, coalesce((SELECT v FROM {table} WHERE id = t.a {clause}), 'none') FROM t ORDER BY id");
            if (!clause.Contains("OFFSET 1", StringComparison.Ordinal))
                _db.AssertSameRows($"SELECT id, coalesce((SELECT DISTINCT v FROM {table} WHERE id = t.a {clause}), 'none') FROM t ORDER BY id");
            _db.AssertSameRows($"SELECT id, EXISTS (SELECT 1 FROM {table} WHERE id = t.a {clause}) FROM t ORDER BY id");
            _db.AssertSameRows($"SELECT id FROM t WHERE EXISTS (SELECT 1 FROM {table} WHERE id = t.a {clause}) ORDER BY id");
            _db.AssertSameRows($"SELECT id FROM t WHERE NOT EXISTS (SELECT 1 FROM {table} WHERE id = t.a {clause}) ORDER BY id");
        }
    }

    [Theory]
    [InlineData("count(*)")]
    [InlineData("count(v)")]
    [InlineData("count(v) + 1")]
    [InlineData("max(v)")]
    [InlineData("sum(id)")]
    [InlineData("group_concat(v)")]
    public void AggregateSubqueries_MatchSqlite(string aggregate)
    {
        foreach (string table in new[] { "u", "k", "i" })
        {
            foreach (string clause in new[] { "", "LIMIT 0", "LIMIT 1", "LIMIT 1 OFFSET 1", "HAVING count(*) > 1" })
            {
                _db.AssertSameRows($"SELECT id, (SELECT {aggregate} FROM {table} WHERE id = t.a {clause}) FROM t ORDER BY id");
                _db.AssertSameRows($"SELECT id, EXISTS (SELECT {aggregate} FROM {table} WHERE id = t.a {clause}) FROM t ORDER BY id");
                _db.AssertSameRows($"SELECT id FROM t WHERE EXISTS (SELECT {aggregate} FROM {table} WHERE id = t.a {clause}) ORDER BY id");
                _db.AssertSameRows($"SELECT {aggregate} FROM {table} {clause}");
            }
        }
    }

    [Theory]
    [InlineData("SELECT id, (SELECT count(*) FROM t s WHERE s.id <> t.id) FROM t ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM t s WHERE s.a = t.a) FROM t ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM t s WHERE s.rowid < t.rowid) FROM t ORDER BY id")]
    [InlineData("SELECT id, (SELECT s.v FROM t s WHERE s.id = t.a) FROM t ORDER BY id")]
    [InlineData("SELECT id, EXISTS (SELECT 1 FROM t s WHERE s.id = t.id + 1) FROM t ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE EXISTS (SELECT 1 FROM t s WHERE s.id = t.a AND s.v IS NOT t.v) ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id = (SELECT max(s.id) FROM t s WHERE s.id >= t.id) ORDER BY id")]
    [InlineData("SELECT x.id, (SELECT count(*) FROM t WHERE id < x.id) FROM t x ORDER BY x.id")]
    [InlineData("SELECT id, (SELECT (SELECT count(*) FROM t q WHERE q.id < s.id AND q.id < t.id) FROM t s WHERE s.id = t.id) FROM t ORDER BY id")]
    [InlineData("SELECT id, (SELECT v FROM k WHERE id = rowid AND id = t.a) FROM t ORDER BY id")]
    public void SelfCorrelation_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Fact]
    public void SelfCorrelation_InUpdateAndDelete_MatchesSqlite()
    {
        _db.ExecBoth("UPDATE k SET v = (SELECT count(*) FROM k o WHERE o.id < k.id)");
        _db.AssertSameRows("SELECT * FROM k ORDER BY id");
        _db.ExecBoth("DELETE FROM k WHERE EXISTS (SELECT 1 FROM k o WHERE o.id = k.id + 1)");
        _db.AssertSameRows("SELECT * FROM k ORDER BY id");
    }

    [Theory]
    [InlineData("SELECT id FROM t WHERE (SELECT max(id = r.f AND z = r.g) FROM (SELECT id AS f, z AS g FROM t) r) ORDER BY id")]
    [InlineData("SELECT id, (SELECT group_concat(id || ':' || f) FROM (SELECT id AS f FROM t WHERE id < 3) r) FROM t ORDER BY id")]
    [InlineData("SELECT id, (WITH r(f, g) AS (SELECT id, z FROM t) SELECT max(t.id = r.f AND t.z = r.g) FROM r) FROM t ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM (SELECT 'B' AS x UNION ALL SELECT 'b') WHERE (t.v COLLATE NOCASE) = x) FROM t ORDER BY id")]
    [InlineData("SELECT n, k.id FROM (SELECT count(*) AS n FROM t) q, k ORDER BY k.id")]
    [InlineData("SELECT n FROM (SELECT count(*) AS n FROM t) WHERE n > 100")]
    [InlineData("SELECT * FROM (SELECT max(id) AS m, 5 AS c FROM t) WHERE c = 6")]
    [InlineData("SELECT id, v FROM (SELECT id + 1 AS f FROM t) r, k WHERE v = 'z'")]
    [InlineData("SELECT f, v FROM (SELECT id AS f FROM t) r JOIN k ON k.id = f ORDER BY id")]
    [InlineData("SELECT * FROM (SELECT id, f FROM (SELECT id AS f FROM t) r, k) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM (SELECT id, z, sum(z) OVER () AS s FROM t) WHERE id > 2 ORDER BY id")]
    [InlineData("SELECT x FROM (SELECT v COLLATE NOCASE AS x FROM t LIMIT 10) WHERE x = 'A' ORDER BY x, 1 COLLATE BINARY")]
    [InlineData("WITH c AS (SELECT * FROM t WHERE id > 2) SELECT * FROM (SELECT count(*) AS n FROM c) AS q WHERE n > 5")]
    [InlineData("WITH c AS (SELECT * FROM t WHERE id > 2) SELECT count(*) FROM c LIMIT 0")]
    [InlineData("WITH c AS (SELECT id FROM t WHERE id > 2 LIMIT 5) SELECT * FROM (SELECT id AS n FROM c LIMIT 1) AS q, k ORDER BY k.id LIMIT 2")]
    public void DerivedTablesInsideSubqueries_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Fact]
    public void RowidLookupByParameter_MatchesOnlyIntegralValues()
    {
        foreach (object value in new object[] { DBNull.Value, "abc", 1.5, "1", 1.0, 0L })
        {
            foreach (string limit in new[] { "", " LIMIT 1 + 1" })
            {
                string sql = "SELECT v FROM k WHERE id = @p" + limit;
                using var sqlite = _db.Sqlite.CreateCommand();
                sqlite.CommandText = sql;
                sqlite.Parameters.AddWithValue("@p", value);
                using var satsavi = _db.Satsavi.CreateCommand();
                satsavi.CommandText = sql;
                satsavi.Parameters.AddWithValue("@p", value);
                Assert.Equal(sqlite.ExecuteScalar()?.ToString(), satsavi.ExecuteScalar()?.ToString());
            }
        }
    }

    [Fact]
    public void LimitedAggregates_InTablesAndViews_MatchSqlite()
    {
        _db.ExecBoth(
            "CREATE TABLE s AS SELECT count(*) AS n FROM t LIMIT 0",
            "INSERT INTO s SELECT max(id) FROM t LIMIT 1 OFFSET 1",
            "INSERT INTO s SELECT max(id) FROM t LIMIT 1",
            "CREATE VIEW lv AS SELECT count(*) AS n FROM t LIMIT 0");
        _db.AssertSameRows("SELECT * FROM s");
        _db.AssertSameRows("SELECT * FROM lv");
    }
}
