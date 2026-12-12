using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalCrossConnectionRefreshTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalCrossConnectionRefreshTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "refresh.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void PageCount_AfterAnotherConnectionGrewTheWal_UsesTheNewSize()
    {
        using SatsaviConnection writer = OpenWalWriter();
        using SatsaviConnection observer = OpenObserver();
        string? sizeBefore = DbHelper.Scalar(observer, "PRAGMA page_count");

        GrowTable(writer);
        string? writerSize = DbHelper.Scalar(writer, "PRAGMA page_count");
        Assert.NotEqual(sizeBefore, writerSize);

        Assert.Equal(writerSize, DbHelper.Scalar(observer, "PRAGMA page_count"));
    }

    [Fact]
    public void IntegrityCheck_AfterAnotherConnectionGrewTheWal_ReportsOk()
    {
        using SatsaviConnection writer = OpenWalWriter();
        using SatsaviConnection observer = OpenObserver();

        GrowTable(writer);

        Assert.Equal("ok", DbHelper.Scalar(observer, "PRAGMA integrity_check"));
        Assert.Equal("400", DbHelper.Scalar(observer, "SELECT count(*) FROM t"));
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void Prepare_AfterAnotherConnectionCreatedATable_SeesTheTable(string journalMode)
    {
        using SatsaviConnection creator = DbHelper.OpenFile(_path);
        Assert.Equal(journalMode, DbHelper.Scalar(creator, $"PRAGMA journal_mode={journalMode}"));
        DbHelper.Exec(creator, "CREATE TABLE first(x)");

        using SatsaviConnection other = DbHelper.OpenFile(_path);
        Assert.Equal("0", DbHelper.Scalar(other, "SELECT count(*) FROM first"));

        DbHelper.Exec(creator, "CREATE TABLE second(x)");
        DbHelper.Exec(creator, "INSERT INTO second VALUES(7)");

        using SatsaviCommand command = other.CreateCommand();
        command.CommandText = "SELECT x FROM second";
        command.Prepare();
        Assert.Equal(7L, command.ExecuteScalar());
    }

    private SatsaviConnection OpenWalWriter()
    {
        SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal("wal", DbHelper.Scalar(writer, "PRAGMA journal_mode=wal"));
        DbHelper.Exec(writer, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        return writer;
    }

    private SatsaviConnection OpenObserver()
    {
        SatsaviConnection observer = DbHelper.OpenFile(_path);
        observer.WalAutoCheckpoint = 0;
        Assert.Equal("ok", DbHelper.Scalar(observer, "PRAGMA integrity_check"));
        return observer;
    }

    private static void GrowTable(SatsaviConnection writer)
        => DbHelper.Exec(writer,
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 400) " +
            "INSERT INTO t SELECT i, printf('%0200d', i) FROM n");
}
