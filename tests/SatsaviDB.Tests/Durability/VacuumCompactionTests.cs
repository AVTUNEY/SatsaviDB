using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VacuumCompactionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");

    public VacuumCompactionTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "data.satsavi");

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    [InlineData("persist")]
    [InlineData("memory")]
    [InlineData("off")]
    [InlineData("wal")]
    public void Vacuum_ShrinksTheFileAndKeepsEveryRow(string journalMode)
    {
        string expected;
        using (var connection = DbHelper.OpenFile(DatabasePath))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
            FillWithEveryKindOfObject(connection);
            DeleteMostRows(connection);
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            long before = new FileInfo(DatabasePath).Length;
            expected = Dump(connection);

            DbHelper.Exec(connection, "VACUUM");

            Assert.Equal(expected, Dump(connection));
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            Assert.Equal("0", DbHelper.Scalar(connection, "PRAGMA freelist_count"));
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            AssertFileMatchesPageCount(connection);
            Assert.InRange(new FileInfo(DatabasePath).Length, 1, before / 2);
            AssertStillWritable(connection);
            expected = Dump(connection);
        }

        using var reopened = DbHelper.OpenFile(DatabasePath);
        Assert.Equal(expected, Dump(reopened));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        AssertStillWritable(reopened);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void Vacuum_MovedRootPagesDoNotMixTheNextRowidsOfTables(string journalMode)
    {
        using var first = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(first, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(first, "CREATE TABLE gone(a)");
        DbHelper.Exec(first, "CREATE TABLE small(a)");
        DbHelper.Exec(first, "CREATE TABLE large(a)");
        using var second = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(second, "INSERT INTO small VALUES ('s1')");
        DbHelper.Exec(second, $"INSERT INTO large SELECT 'l' || x FROM ({Numbers(50)})");
        DbHelper.Exec(second, "INSERT INTO small VALUES ('s2')");

        DbHelper.Exec(first, "DROP TABLE gone");
        DbHelper.Exec(first, "VACUUM");
        Assert.Equal("50", DbHelper.Scalar(second, "SELECT count(*) FROM large"));
        foreach (var connection in new[] { second, first, second })
        {
            DbHelper.Exec(connection, "INSERT INTO large VALUES ('more')");
            DbHelper.Exec(connection, "INSERT INTO small VALUES ('more')");
        }

        Assert.Equal("53 53", DbHelper.Scalar(first, "SELECT count(*) || ' ' || max(rowid) FROM large"));
        Assert.Equal("5 5", DbHelper.Scalar(first, "SELECT count(*) || ' ' || max(rowid) FROM small"));
        Assert.Equal("53 53", DbHelper.Scalar(second, "SELECT count(*) || ' ' || max(rowid) FROM large"));
        Assert.Equal("ok", DbHelper.Scalar(second, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Vacuum_KeepsTheSnapshotOfAWalReaderAndTruncatesAfterIt()
    {
        using var writer = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(writer, "PRAGMA journal_mode = wal");
        DbHelper.Exec(writer, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)");
        DbHelper.Exec(writer, $"INSERT INTO t SELECT x, printf('%0500d', x) FROM ({Numbers(2000)})");
        writer.Checkpoint(SatsaviCheckpointMode.Truncate);
        long before = new FileInfo(DatabasePath).Length;
        using var reader = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(reader, "BEGIN");
        Assert.Equal("2000", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        DbHelper.Exec(writer, "DELETE FROM t WHERE a > 10");
        DbHelper.Exec(writer, "VACUUM");
        writer.Checkpoint(SatsaviCheckpointMode.Passive);

        Assert.Equal(before, new FileInfo(DatabasePath).Length);
        Assert.Equal("2000 2001000", DbHelper.Scalar(reader, "SELECT count(*) || ' ' || sum(CAST(b AS INTEGER)) FROM t"));
        Assert.Equal("10", DbHelper.Scalar(writer, "SELECT count(*) FROM t"));
        DbHelper.Exec(reader, "COMMIT");
        Assert.Equal("10 55", DbHelper.Scalar(reader, "SELECT count(*) || ' ' || sum(CAST(b AS INTEGER)) FROM t"));

        writer.Checkpoint(SatsaviCheckpointMode.Truncate);
        AssertFileMatchesPageCount(writer);
        AssertFileMatchesPageCount(reader);
        Assert.InRange(new FileInfo(DatabasePath).Length, 1, before / 20);
        DbHelper.Exec(reader, $"INSERT INTO t SELECT x + 100, printf('%0500d', x) FROM ({Numbers(300)})");
        Assert.Equal("310", DbHelper.Scalar(writer, "SELECT count(*) FROM t"));
        reader.Checkpoint(SatsaviCheckpointMode.Truncate);
        AssertFileMatchesPageCount(writer);
        Assert.Equal("ok", DbHelper.Scalar(writer, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void Vacuum_OfAnAttachedDatabaseLeavesTheMainDatabaseAlone(string journalMode)
    {
        string otherPath = Path.Combine(_directory, "other.satsavi");
        using (var other = DbHelper.OpenFile(otherPath))
        {
            DbHelper.Exec(other, $"PRAGMA journal_mode = {journalMode}");
            DbHelper.Exec(other, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)");
            DbHelper.Exec(other, $"INSERT INTO t SELECT x, printf('%0300d', x) FROM ({Numbers(1000)})");
            DbHelper.Exec(other, "DELETE FROM t WHERE a > 5");
        }
        using var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, "CREATE TABLE m(a)");
        DbHelper.Exec(connection, $"INSERT INTO m SELECT x FROM ({Numbers(3000)})");
        DbHelper.Exec(connection, "DELETE FROM m");
        string mainPages = DbHelper.Scalar(connection, "PRAGMA page_count")!;
        DbHelper.Exec(connection, $"ATTACH '{otherPath}' AS other");

        DbHelper.Exec(connection, "VACUUM other");

        Assert.Equal(mainPages, DbHelper.Scalar(connection, "PRAGMA page_count"));
        Assert.Equal("5 15", DbHelper.Scalar(connection, "SELECT count(*) || ' ' || sum(CAST(b AS INTEGER)) FROM other.t"));
        DbHelper.Exec(connection, "INSERT INTO other.t VALUES (6, 'six')");
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO other.t VALUES (7, 'six')"));
        DbHelper.Exec(connection, "DETACH other");
        using var reopened = DbHelper.OpenFile(otherPath);
        reopened.Checkpoint(SatsaviCheckpointMode.Truncate);
        Assert.Equal("6", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        AssertFileMatchesPageCount(reopened, otherPath);
        Assert.InRange(new FileInfo(otherPath).Length, 1, 10 * 4096);
    }

    [Fact]
    public void Vacuum_WorksInMemoryAndIgnoresTheTempDatabase()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        FillWithEveryKindOfObject(connection);
        DbHelper.Exec(connection, "CREATE TEMP TABLE scratch(a)");
        DbHelper.Exec(connection, "INSERT INTO scratch VALUES (1), (2)");
        DeleteMostRows(connection);
        string expected = Dump(connection);
        int before = int.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!);

        DbHelper.Exec(connection, "VACUUM temp");
        DbHelper.Exec(connection, "VACUUM");

        Assert.InRange(int.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!), 1, before / 2);
        Assert.Equal(expected, Dump(connection));
        Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM scratch"));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        AssertStillWritable(connection);
    }

    [Fact]
    public void Vacuum_IsRefusedInTransactionsAndForUnknownDatabases()
    {
        using var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        Assert.Equal("unknown database nosuch",
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "VACUUM nosuch")).Message);
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
        Assert.Equal("cannot VACUUM from within a transaction",
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "VACUUM")).Message);
        DbHelper.Exec(connection, "COMMIT");
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
    }

    [Fact]
    public void Vacuum_OfAnEmptyDatabaseAndTwiceInARowChangesNothing()
    {
        using var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, "VACUUM");
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        DbHelper.Exec(connection, $"INSERT INTO t SELECT x FROM ({Numbers(2000)})");
        DbHelper.Exec(connection, "VACUUM");
        string pages = DbHelper.Scalar(connection, "PRAGMA page_count")!;
        DbHelper.Exec(connection, "VACUUM");

        Assert.Equal(pages, DbHelper.Scalar(connection, "PRAGMA page_count"));
        Assert.Equal("2000 2001000", DbHelper.Scalar(connection, "SELECT count(*) || ' ' || sum(a) FROM t"));
        AssertFileMatchesPageCount(connection);
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void VacuumInto_WritesACompactCopyWhileAnotherConnectionReads(string journalMode)
    {
        string target = Path.Combine(_directory, "copy.satsavi");
        using var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
        FillWithEveryKindOfObject(connection);
        DeleteMostRows(connection);
        string expected = Dump(connection);
        using var reader = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(reader, "BEGIN");
        DbHelper.Scalar(reader, "SELECT count(*) FROM wide");

        DbHelper.Exec(connection, $"VACUUM INTO '{target}'");

        DbHelper.Exec(reader, "COMMIT");
        using var copy = DbHelper.OpenFile(target);
        Assert.Equal(expected, Dump(copy));
        Assert.Equal("ok", DbHelper.Scalar(copy, "PRAGMA integrity_check"));
        Assert.Equal("0", DbHelper.Scalar(copy, "PRAGMA freelist_count"));
        AssertFileMatchesPageCount(copy, target);
        AssertStillWritable(copy);
        AssertStillWritable(connection);
    }

    [Fact]
    public void VacuumInto_SavesAMemoryDatabase()
    {
        string target = Path.Combine(_directory, "copy.satsavi");
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        FillWithEveryKindOfObject(connection);
        DbHelper.Exec(connection, $"VACUUM INTO '{target}'");

        using var copy = DbHelper.OpenFile(target);
        Assert.Equal(Dump(connection), Dump(copy));
        Assert.Equal("ok", DbHelper.Scalar(copy, "PRAGMA integrity_check"));
    }

    internal static string Numbers(int count)
        => $"WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < {count}) SELECT x FROM n";

    internal static void FillWithEveryKindOfObject(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "CREATE TABLE wide(a INTEGER PRIMARY KEY, b TEXT, c BLOB, d REAL)");
        DbHelper.Exec(connection, "CREATE INDEX wide_b ON wide(b, d)");
        DbHelper.Exec(connection, "CREATE INDEX wide_part ON wide(d) WHERE a % 2 = 0");
        DbHelper.Exec(connection, "INSERT INTO wide SELECT x, printf('%d-%0*d', x % 7, x % 900, x), " +
            $"zeroblob((x % 5) * 3000), x * 1.5 FROM ({Numbers(1200)})");
        DbHelper.Exec(connection, "CREATE TABLE longkeys(k TEXT UNIQUE, n)");
        DbHelper.Exec(connection, $"INSERT INTO longkeys SELECT printf('%05d%04000d', x, x), x FROM ({Numbers(150)})");
        DbHelper.Exec(connection, "CREATE TABLE pairs(a TEXT, b INTEGER, c, PRIMARY KEY(a, b)) WITHOUT ROWID");
        DbHelper.Exec(connection, $"INSERT INTO pairs SELECT 'p' || (x % 10), x, x * 2 FROM ({Numbers(800)})");
        DbHelper.Exec(connection, "CREATE TABLE counted(id INTEGER PRIMARY KEY AUTOINCREMENT, v)");
        DbHelper.Exec(connection, $"INSERT INTO counted(v) SELECT x FROM ({Numbers(40)})");
        DbHelper.Exec(connection, "CREATE TABLE signed(a INTEGER PRIMARY KEY, b)");
        DbHelper.Exec(connection, $"INSERT INTO signed SELECT (x - 300) * 1000000007, x FROM ({Numbers(600)})");
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE docs USING fts5(body)");
        DbHelper.Exec(connection, $"INSERT INTO docs SELECT 'word' || (x % 9) || ' common' FROM ({Numbers(60)})");
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE boxes USING rtree(id, x0, x1)");
        DbHelper.Exec(connection, $"INSERT INTO boxes SELECT x, x, x + 2 FROM ({Numbers(60)})");
        DbHelper.Exec(connection, "CREATE VIEW totals AS SELECT count(*) AS n FROM wide");
        DbHelper.Exec(connection, "CREATE TRIGGER logged AFTER INSERT ON signed BEGIN INSERT INTO counted(v) VALUES (new.a); END");
        for (int i = 0; i < 60; i++)
        {
            string columns = string.Join(", ", Enumerable.Range(0, i == 30 ? 900 : 12).Select(column => $"column_number_{column} TEXT"));
            DbHelper.Exec(connection, $"CREATE TABLE extra{i}({columns})");
            DbHelper.Exec(connection, $"INSERT INTO extra{i}(column_number_0) VALUES ('value {i}')");
        }
        DbHelper.Exec(connection, "COMMIT");
    }

    internal static void DeleteMostRows(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "DELETE FROM wide WHERE a % 6 <> 0");
        DbHelper.Exec(connection, "DELETE FROM longkeys WHERE n % 4 <> 0");
        DbHelper.Exec(connection, "DELETE FROM pairs WHERE b > 200");
        DbHelper.Exec(connection, "DELETE FROM signed WHERE b % 3 <> 0");
        DbHelper.Exec(connection, "DELETE FROM counted WHERE id > 30");
        for (int i = 0; i < 20; i++)
            DbHelper.Exec(connection, $"DROP TABLE extra{i}");
    }

    internal static string Dump(SatsaviConnection connection)
    {
        var lines = new List<string>();
        foreach (string[] row in DbHelper.Query(connection,
            "SELECT type, name, tbl_name, sql FROM satsavi_master WHERE type <> 'satsavi_rowid_rule' ORDER BY type, name"))
            lines.Add(string.Join("|", row));
        foreach (string table in DbHelper.Column(connection,
            "SELECT name FROM satsavi_master WHERE type = 'table' ORDER BY name"))
        {
            lines.Add(table);
            foreach (string[] row in DbHelper.Query(connection, $"SELECT * FROM \"{table}\" ORDER BY 1, 2"
                .Replace("ORDER BY 1, 2", table == "docs" ? "ORDER BY 1" : "ORDER BY 1, 2", StringComparison.Ordinal)))
                lines.Add(string.Join("|", row));
        }

        foreach (string query in new[]
        {
            "SELECT a, length(c), hex(substr(c, 1, 4)) FROM wide ORDER BY b, d",
            "SELECT a FROM wide INDEXED BY wide_part WHERE a % 2 = 0 AND d > 30 ORDER BY d",
            "SELECT n FROM longkeys WHERE k > '00050' ORDER BY k",
            "SELECT n FROM totals",
            "SELECT rowid FROM docs WHERE docs MATCH 'word3' ORDER BY rowid",
            "SELECT id FROM boxes WHERE x0 > 20 AND x1 < 40 ORDER BY id",
            "SELECT name, seq FROM satsavi_sequence",
        })
        {
            lines.Add(query);
            foreach (string[] row in DbHelper.Query(connection, query))
                lines.Add(string.Join("|", row));
        }

        return string.Join("\n", lines);
    }

    private void AssertFileMatchesPageCount(SatsaviConnection connection, string? path = null)
        => Assert.Equal(
            long.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!) * long.Parse(DbHelper.Scalar(connection, "PRAGMA page_size")!),
            new FileInfo(path ?? DatabasePath).Length);

    internal static void AssertStillWritable(SatsaviConnection connection)
    {
        int counted = int.Parse(DbHelper.Scalar(connection, "SELECT seq FROM satsavi_sequence WHERE name = 'counted'")!);
        string key = Guid.NewGuid().ToString("N");
        DbHelper.Exec(connection, $"INSERT INTO wide(b, d) SELECT '{key}' || x, x FROM ({Numbers(200)})");
        DbHelper.Exec(connection, $"INSERT INTO longkeys VALUES ('{key}', 5000)");
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, $"INSERT INTO longkeys VALUES ('{key}', 5001)"));
        DbHelper.Exec(connection, "INSERT INTO signed(b) VALUES ('new')");
        DbHelper.Exec(connection, "INSERT INTO docs VALUES ('word3 again')");
        DbHelper.Exec(connection, $"CREATE TABLE \"after {key}\"(a UNIQUE)");
        DbHelper.Exec(connection, $"DROP TABLE \"after {key}\"");
        Assert.Equal("200", DbHelper.Scalar(connection, $"SELECT count(*) FROM wide WHERE b LIKE '{key}%'"));
        Assert.Equal((counted + 1).ToString(), DbHelper.Scalar(connection, "SELECT max(id) FROM counted"));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }
}
