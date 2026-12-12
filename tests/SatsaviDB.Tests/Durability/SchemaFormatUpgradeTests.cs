using System.Security.Cryptography;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaFormatUpgradeTests : IDisposable
{
    private const int BaselineFormat = 4;
    private const int TriggerAndVirtualTableFormat = 5;
    private const int IntegerPrimaryKeyRuleFormat = 6;
    private const int CollatedIndexOrderFormat = 7;
    private readonly string _tempDir;
    private readonly string _path;

    public SchemaFormatUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "format.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void CurrentSchemaFormat_IsSeven()
    {
        Assert.Equal(CollatedIndexOrderFormat, SatsaviFileFormat.CurrentSchemaFormat);
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void DatabaseWithoutTriggersOrVirtualTables_KeepsBaselineFormat(string journalMode)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT UNIQUE)");
            DbHelper.Exec(connection, "CREATE INDEX t_b ON t(b)");
            DbHelper.Exec(connection, "CREATE VIEW v AS SELECT a FROM t");
            DbHelper.Exec(connection, "ALTER TABLE t ADD COLUMN c");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(1, 'x', 2)");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Theory]
    [InlineData("wal", "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES(new.a); END")]
    [InlineData("delete", "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES(new.a); END")]
    [InlineData("wal", "CREATE VIRTUAL TABLE docs USING fts5(body)")]
    [InlineData("delete", "CREATE VIRTUAL TABLE docs USING fts5(body)")]
    [InlineData("wal", "CREATE VIRTUAL TABLE boxes USING rtree(id, x0, x1)")]
    [InlineData("delete", "CREATE VIRTUAL TABLE boxes USING rtree(id, x0, x1)")]
    public void CatalogRowOlderBuildsCannotRead_RaisesFormatInTheSameTransaction(string journalMode, string ddl)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, "CREATE TABLE t(a)");
            DbHelper.Exec(connection, "CREATE TABLE log(a)");
            DbHelper.Exec(connection, ddl);
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(TriggerAndVirtualTableFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void RolledBackTrigger_LeavesBaselineFormat()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(a)");
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END");
            DbHelper.Exec(connection, "ROLLBACK");
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void DroppingTheLastTrigger_DoesNotLowerTheFormat()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(a)");
            DbHelper.Exec(connection, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT 1; END");
            DbHelper.Exec(connection, "DROP TRIGGER tr");
            DbHelper.Exec(connection, "CREATE TRIGGER tr2 AFTER INSERT ON t BEGIN SELECT 1; END");
        }

        Assert.Equal(TriggerAndVirtualTableFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void ReleasedBaselineFixtureCopy_UpgradesOnlyWhenATriggerIsAdded()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v1.0", "basic.satsavi");
        byte[] fixtureHash = SHA256.HashData(File.ReadAllBytes(fixture));
        File.Copy(fixture, _path);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "INSERT INTO fixture_rows VALUES(2, 'second')");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }
        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection,
                "CREATE TRIGGER fixture_guard BEFORE DELETE ON fixture_rows BEGIN SELECT RAISE(ABORT, 'kept'); END");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(TriggerAndVirtualTableFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("v1-compatible", DbHelper.Scalar(reopened, "SELECT value FROM fixture_rows WHERE id=1"));
        SatsaviException error = Assert.Throws<SatsaviException>(
            () => DbHelper.Exec(reopened, "DELETE FROM fixture_rows"));
        Assert.Equal("kept", error.Message);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal(fixtureHash, SHA256.HashData(File.ReadAllBytes(fixture)));
    }
}
