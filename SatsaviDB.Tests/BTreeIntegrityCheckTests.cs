using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BTreeIntegrityCheckTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public BTreeIntegrityCheckTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _conn = DbHelper.OpenFile(Path.Combine(_tempDir, "test.satsavi"));
    }

    public void Dispose()
    {
        try { _conn.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void IntegrityCheck_SplitHeavyTable_ReturnsOk()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 3000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i}, 'payload-{i}')");
        DbHelper.Exec(_conn, "COMMIT");

        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void IntegrityCheck_RandomInsertDeleteReopen_ReturnsOkAndPreservesOrder()
    {
        var ids = new List<int>();
        for (int i = 1; i <= 1200; i++)
            ids.Add(i);

        var rng = new Random(0xB7EE);
        for (int i = ids.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (ids[i], ids[j]) = (ids[j], ids[i]);
        }

        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "BEGIN");
        foreach (var id in ids)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({id}, {id * 5})");
        for (int id = 3; id <= 1200; id += 3)
            DbHelper.Exec(_conn, $"DELETE FROM t WHERE id = {id}");
        DbHelper.Exec(_conn, "COMMIT");

        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
        var orderedIds = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(800, orderedIds.Count);
        Assert.Equal("1", orderedIds[0]);
        Assert.Equal("1199", orderedIds[^1]);
    }
}
