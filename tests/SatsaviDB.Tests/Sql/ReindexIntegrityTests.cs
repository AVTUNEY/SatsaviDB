using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ReindexIntegrityTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public ReindexIntegrityTests()
    {
        _db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, b TEXT COLLATE NOCASE, c TEXT UNIQUE)",
            "INSERT INTO t VALUES (1, 5, 'x', 'c1'), (2, 3, 'Y', 'c2'), (3, 5, 'z', NULL), (4, NULL, NULL, NULL)",
            "ALTER TABLE t ADD COLUMN d INTEGER DEFAULT 7",
            "INSERT INTO t VALUES (5, 9, 'w', 'c5', 1)",
            "CREATE INDEX t_a ON t(a)",
            "CREATE INDEX t_b ON t(b)",
            "CREATE INDEX t_partial ON t(a) WHERE a > 3",
            "CREATE INDEX t_expr ON t(a + 1)",
            "CREATE INDEX t_d ON t(d)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("REINDEX")]
    [InlineData("REINDEX t")]
    [InlineData("REINDEX t_a")]
    [InlineData("REINDEX main.t")]
    public void Reindex_KeepsIndexesConsistent(string reindex)
    {
        string[] queries =
        {
            "SELECT id FROM t WHERE a = 5 ORDER BY id",
            "SELECT id FROM t WHERE a > 3 ORDER BY id",
            "SELECT id FROM t WHERE d = 7 ORDER BY id",
            "SELECT count(*) FROM t WHERE a = 5",
            "SELECT id FROM t WHERE c = 'c2'",
            "SELECT id FROM t WHERE a + 1 = 6 ORDER BY id",
        };

        _db.Exec(reindex);
        _db.AssertIntegrityOk();
        foreach (string sql in queries)
            _db.AssertSameRows(sql);

        _db.Exec(reindex, "INSERT INTO t VALUES (6, 5, 'v', 'c6', 7)", "DELETE FROM t WHERE id = 1", reindex);
        _db.AssertIntegrityOk();
        foreach (string sql in queries)
            _db.AssertSameRows(sql);

        _db.Reopen();
        _db.AssertIntegrityOk();
        foreach (string sql in queries)
            _db.AssertSameRows(sql);
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(_db.Satsavi, "INSERT INTO t VALUES (7, 1, 'u', 'c2', 0)"));
    }
}
