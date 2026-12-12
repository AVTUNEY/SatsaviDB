using Xunit;

namespace SatsaviDB.Tests;

public sealed class RTreeDmlDifferentialTests
{
    private const string AllRows = "SELECT id, x0, x1 FROM r ORDER BY id";

    [Fact]
    public void Insert_ResolvesIdConflictsLikeSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1)",
            "INSERT INTO r VALUES (1, 5, 6)",
            AllRows,
            "INSERT OR IGNORE INTO r VALUES (1, 5, 6), (2, 7, 8)",
            AllRows,
            "INSERT OR REPLACE INTO r VALUES (1, 5, 6)",
            AllRows,
            "SELECT count(*) FROM r");
    }

    [Fact]
    public void Insert_AssignsTheNextIdAfterTheLargestStoredId()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (NULL, 0, 1)",
            "INSERT INTO r VALUES (10, 0, 1), (NULL, 2, 3)",
            AllRows,
            "DELETE FROM r WHERE id >= 10",
            "INSERT INTO r(x0, x1) VALUES (4, 5)",
            AllRows,
            "DELETE FROM r",
            "INSERT INTO r VALUES (-5, 0, 1)",
            "INSERT INTO r VALUES (NULL, 0, 1)",
            AllRows);
    }

    [Fact]
    public void Insert_AfterTheLargestRowid_PicksAnUnusedId()
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)");
        DbHelper.Exec(connection, "INSERT INTO r VALUES (9223372036854775807, 0, 1)");
        DbHelper.Exec(connection, "INSERT INTO r VALUES (NULL, 2, 3)");
        Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM r"));
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM r WHERE id > 0 AND id < 9223372036854775807"));
    }

    [Fact]
    public void Update_MovesRowsWhenTheIdChanges()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6), (3, 8, 9)",
            "UPDATE r SET id = 20 WHERE id = 2",
            AllRows,
            "UPDATE r SET id = 3, x1 = 50 WHERE id = 1",
            AllRows,
            "UPDATE r SET id = id, x0 = x0 - 1",
            AllRows,
            "UPDATE r SET id = id + 100 WHERE id > 2",
            AllRows,
            "SELECT id FROM r WHERE x0 >= 4 AND x1 <= 7",
            "SELECT count(*) FROM r",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void ConflictClauses_KeepOrUndoRowsLikeSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6)",
            "INSERT OR FAIL INTO r VALUES (3, 7, 8), (1, 7, 8), (4, 7, 8)",
            AllRows,
            "INSERT OR ABORT INTO r VALUES (5, 7, 8), (1, 7, 8)",
            AllRows,
            "UPDATE OR IGNORE r SET id = 2 WHERE id = 1",
            AllRows,
            "UPDATE OR REPLACE r SET id = 2 WHERE id = 1",
            AllRows,
            "UPDATE r SET id = NULL WHERE id = 3",
            AllRows,
            "BEGIN",
            "INSERT INTO r VALUES (8, 0, 1)",
            "INSERT OR ROLLBACK INTO r VALUES (9, 0, 1), (8, 0, 1)",
            AllRows);
    }

    [Fact]
    public void UpdateAndDelete_WithRangePredicatesMatchSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6), (3, 8, 9), (4, 20, 30)",
            "UPDATE r SET x1 = x1 + 0.5 WHERE x0 >= 5 AND x1 <= 10",
            AllRows,
            "DELETE FROM r WHERE x0 > 6 AND x1 < 25",
            AllRows,
            "INSERT INTO r SELECT id + 10, x0, x1 FROM r",
            AllRows,
            "SELECT id FROM r WHERE x1 <= 7 ORDER BY id");
    }

    [Fact]
    public void NegativeCoordinates_KeepTheirSign()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, -4, -2), (2, -300, -200), (3, -70000, 70000), (4, -5000000, -1), (-9, -0.5, 0)",
            AllRows,
            "SELECT id FROM r WHERE x0 >= -300 AND x1 <= 0 ORDER BY id");
    }

    [Fact]
    public void Delete_WithIdRangesRemovesTheMatchingRows()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6), (3, 8, 9), (4, 9, 9), (5, 9, 9)",
            "DELETE FROM r WHERE id >= 5",
            AllRows,
            "DELETE FROM r WHERE id < 2",
            AllRows,
            "DELETE FROM r WHERE id BETWEEN 3 AND 10 AND x0 < 9",
            AllRows,
            "DELETE FROM r WHERE id = 2",
            AllRows);
    }

    [Fact]
    public void Select_ByIdAndInIdOrderMatchesSqliteAfterRowsWereReplaced()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (3, 0, 1), (1, 5, 6), (2, 8, 9), (7, 1, 2)",
            "DELETE FROM r WHERE id = 2",
            "INSERT INTO r VALUES (9, 2, 3), (2, 4, 5), (4, 4, 5)",
            AllRows,
            "SELECT id FROM r ORDER BY id DESC",
            "SELECT id FROM r WHERE id >= 3 ORDER BY id",
            "SELECT id FROM r WHERE id > 1 AND id <= 4 ORDER BY id",
            "SELECT id FROM r WHERE x0 >= 1 AND x1 <= 6 ORDER BY id LIMIT 3",
            "SELECT min(id), max(id), count(*) FROM r",
            "SELECT count(*) FROM r WHERE id >= 3",
            "SELECT x0 FROM r WHERE id = 7");
    }

    [Fact]
    public void Select_WithTheTableAsInnerJoinSideScansItForEveryOuterRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)",
            "INSERT INTO r VALUES (1, 0, 1), (2, 5, 6), (3, 8, 9)",
            "CREATE TABLE t(a)",
            "INSERT INTO t VALUES (1), (2), (3)",
            "SELECT a, id FROM t, r ORDER BY a, id",
            "SELECT a, id FROM t JOIN r ON r.id = t.a ORDER BY a, id",
            "SELECT a, id FROM t LEFT JOIN r ON r.x0 > t.a ORDER BY a, id",
            "SELECT a.id, b.id FROM r a, r b WHERE a.x0 < b.x0 ORDER BY a.id, b.id");
    }
}
