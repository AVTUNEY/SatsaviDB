using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ViewProjectionDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public ViewProjectionDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(a, b, c)",
            "INSERT INTO t VALUES (1, 2, 3)",
            "INSERT INTO t VALUES (4, 5, 6)",
            "INSERT INTO t VALUES (4, 7, 8)",
            "CREATE TABLE u(a, x)",
            "INSERT INTO u VALUES (1, 'u1')",
            "INSERT INTO u VALUES (4, 'u4')",
            "CREATE VIEW v_one AS SELECT a FROM t",
            "CREATE VIEW v_expr AS SELECT a AS aa, b + c AS s FROM t",
            "CREATE VIEW v_join AS SELECT t.a, u.x FROM t JOIN u ON t.a = u.a",
            "CREATE VIEW v_union AS SELECT a FROM t UNION ALL SELECT x FROM u",
            "CREATE VIEW v_on_view AS SELECT * FROM v_expr",
            "CREATE VIEW v_col_of_view AS SELECT s FROM v_expr",
            "CREATE VIEW v_star AS SELECT * FROM t",
            "CREATE VIEW v_table_star AS SELECT t.*, u.x FROM t JOIN u USING (a)",
            "CREATE VIEW v_using AS SELECT * FROM t JOIN u USING (a)",
            "CREATE VIEW v_group AS SELECT a, count(*) AS n, sum(b) FROM t GROUP BY a",
            "CREATE VIEW v_distinct AS SELECT DISTINCT a FROM t",
            "CREATE VIEW v_limit AS SELECT a, b FROM t ORDER BY b DESC LIMIT 2",
            "CREATE VIEW v_where AS SELECT * FROM t WHERE b > 2",
            "CREATE VIEW v_where_on_view AS SELECT * FROM v_where WHERE c > 6");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT * FROM v_one ORDER BY a")]
    [InlineData("SELECT * FROM v_expr ORDER BY aa, s")]
    [InlineData("SELECT * FROM v_join ORDER BY a")]
    [InlineData("SELECT * FROM v_union ORDER BY 1")]
    [InlineData("SELECT * FROM v_on_view ORDER BY aa, s")]
    [InlineData("SELECT * FROM v_col_of_view ORDER BY s")]
    [InlineData("SELECT * FROM v_star ORDER BY b")]
    [InlineData("SELECT * FROM v_table_star ORDER BY b")]
    [InlineData("SELECT * FROM v_using ORDER BY b")]
    [InlineData("SELECT * FROM v_group ORDER BY a")]
    [InlineData("SELECT * FROM v_distinct ORDER BY a")]
    [InlineData("SELECT * FROM v_limit")]
    [InlineData("SELECT * FROM v_where ORDER BY b")]
    [InlineData("SELECT * FROM v_where_on_view")]
    [InlineData("SELECT v_expr.* FROM v_expr ORDER BY aa, s")]
    [InlineData("SELECT * FROM v_one, v_col_of_view ORDER BY 1, 2")]
    [InlineData("SELECT * FROM v_where JOIN u ON v_where.a = u.a ORDER BY b")]
    [InlineData("SELECT v_where.*, u.x FROM v_where JOIN u ON v_where.a = u.a ORDER BY b")]
    [InlineData("SELECT * FROM v_group WHERE n > 1")]
    [InlineData("SELECT * FROM v_where WHERE a = 4 ORDER BY b LIMIT 1")]
    [InlineData("SELECT count(*) FROM v_expr")]
    [InlineData("SELECT a, count(*) FROM v_where GROUP BY a ORDER BY a")]
    public void SelectStarFromView_ReturnsTheViewProjection(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT * FROM (SELECT * FROM t) ORDER BY b")]
    [InlineData("SELECT * FROM (SELECT * FROM t) WHERE a = 4 ORDER BY b")]
    [InlineData("SELECT s.* FROM (SELECT a, b + c AS s FROM t) s WHERE 1 ORDER BY s")]
    [InlineData("SELECT * FROM (SELECT t.*, u.x FROM t JOIN u USING (a)) ORDER BY b")]
    [InlineData("SELECT * FROM (SELECT * FROM t JOIN u USING (a)) WHERE 1 ORDER BY b")]
    [InlineData("SELECT * FROM (SELECT * FROM t NATURAL JOIN u) WHERE 1 ORDER BY b")]
    [InlineData("SELECT * FROM (SELECT * FROM (VALUES (1, 2))) WHERE 1")]
    [InlineData("SELECT * FROM (SELECT * FROM t) s JOIN u ON s.a = u.a ORDER BY b")]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT * FROM c WHERE a = 4 ORDER BY b")]
    [InlineData("SELECT t.* FROM t JOIN u ON t.a = u.a ORDER BY b")]
    [InlineData("SELECT u.x, t.* FROM t JOIN u ON t.a = u.a ORDER BY b")]
    [InlineData("SELECT t.*, u.* FROM t JOIN u ON t.a = u.a ORDER BY b")]
    public void StarOverDerivedTablesAndJoins_MatchesSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void SelectStarFromView_SeesColumnsAddedToTheBaseTable()
    {
        _db.ExecBoth("ALTER TABLE t ADD COLUMN d DEFAULT 9");
        _db.AssertSameRows("SELECT * FROM v_star ORDER BY b");
        _db.AssertSameRows("SELECT * FROM v_where WHERE a = 4 ORDER BY b");
    }

    [Fact]
    public void SelectStarFromView_HasTheViewColumnNames()
    {
        var names = new List<string>();
        using var command = _db.Satsavi.CreateCommand();
        command.CommandText = "SELECT * FROM v_expr";
        using var reader = command.ExecuteReader();
        for (int i = 0; i < reader.FieldCount; i++)
            names.Add(reader.GetName(i));
        Assert.Equal(new[] { "aa", "s" }, names);
    }
}
