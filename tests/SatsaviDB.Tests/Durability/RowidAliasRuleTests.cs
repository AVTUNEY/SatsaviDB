using System.Security.Cryptography;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RowidAliasRuleTests : IDisposable
{
    private const int BaselineFormat = 4;
    private const int IntegerPrimaryKeyRuleFormat = 6;
    private const string RuleRowType = "satsavi_rowid_rule";
    private readonly string _tempDir;
    private readonly string _path;

    public RowidAliasRuleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "rule.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Theory]
    [InlineData("wal", "CREATE TABLE d(a INT PRIMARY KEY, b)")]
    [InlineData("delete", "CREATE TABLE d(a INT PRIMARY KEY, b)")]
    [InlineData("wal", "CREATE TABLE d(a INTEGER PRIMARY KEY DESC, b)")]
    [InlineData("wal", "CREATE TABLE d(a INTEGER(10) PRIMARY KEY, b)")]
    [InlineData("delete", "CREATE TABLE d(a INTEGER, b, PRIMARY KEY(a))")]
    public void TableWhoseKeyOlderBuildsReadDifferently_RaisesFormatAndKeepsItsRuleAfterReopen(
        string journalMode, string ddl)
    {
        bool aliasExpected = ddl.Contains("PRIMARY KEY(a)", StringComparison.Ordinal);
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, ddl);
            DbHelper.Exec(connection, "INSERT INTO d VALUES(5, 'x')");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(IntegerPrimaryKeyRuleFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1", DbHelper.Scalar(reopened, $"SELECT count(*) FROM satsavi_master WHERE type = '{RuleRowType}' AND name = 'd'"));
        Assert.Equal(aliasExpected ? "5|5" : "1|5", string.Join("|", DbHelper.Query(reopened, "SELECT rowid, a FROM d")[0]));
        if (aliasExpected)
        {
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO d VALUES('abc', 'y')"));
        }
        else
        {
            DbHelper.Exec(reopened, "INSERT INTO d VALUES('abc', 'y')");
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO d VALUES(5, 'z')"));
        }
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("CREATE TABLE d(a INTEGER PRIMARY KEY, b)")]
    [InlineData("CREATE TABLE d(a TEXT PRIMARY KEY, b)")]
    [InlineData("CREATE TABLE d(a BIGINT PRIMARY KEY, b)")]
    [InlineData("CREATE TABLE d(a INT, b, PRIMARY KEY(a))")]
    [InlineData("CREATE TABLE d(a INT PRIMARY KEY, b) WITHOUT ROWID")]
    public void TableThatBothRulesReadAlike_KeepsBaselineFormatAndHasNoRuleRow(string ddl)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, ddl);
            DbHelper.Exec(connection, "INSERT INTO d VALUES(5, 'x')");
            Assert.Equal("0", DbHelper.Scalar(connection, $"SELECT count(*) FROM satsavi_master WHERE type = '{RuleRowType}'"));
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void RolledBackTable_LeavesBaselineFormat()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "CREATE TABLE d(a INT PRIMARY KEY, b)");
            DbHelper.Exec(connection, "ROLLBACK");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void TableWithoutRuleRow_KeepsTheLegacyAliasNextToNewTables()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE legacy(a INTEGER PRIMARY KEY, b)");
            DbHelper.Exec(connection, "INSERT INTO legacy VALUES(7, 'x')");
            DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
            DbHelper.Exec(connection,
                "UPDATE satsavi_master SET sql = 'CREATE TABLE legacy(a INT PRIMARY KEY, b)' WHERE name = 'legacy'");
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            AssertLegacyAlias(connection);
            DbHelper.Exec(connection, "CREATE TABLE fresh(a INT PRIMARY KEY, b)");
            DbHelper.Exec(connection, "INSERT INTO fresh VALUES(7, 'x')");
            AssertLegacyAlias(connection);
        }

        Assert.Equal(IntegerPrimaryKeyRuleFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertLegacyAlias(reopened);
        Assert.Equal("1|7", string.Join("|", DbHelper.Query(reopened, "SELECT rowid, a FROM fresh")[0]));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void RenameAndDrop_KeepTheRuleRowWithItsTable()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE d(a INT PRIMARY KEY, b)");
            DbHelper.Exec(connection, "INSERT INTO d VALUES(5, 'x')");
            DbHelper.Exec(connection, "ALTER TABLE d RENAME TO e");
            DbHelper.Exec(connection, "ALTER TABLE e ADD COLUMN c DEFAULT 1");
            DbHelper.Exec(connection, "ALTER TABLE e RENAME COLUMN b TO bb");
        }

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal(["e|e|0"], RuleRows(connection));
            Assert.Equal("1|5|x|1", string.Join("|", DbHelper.Query(connection, "SELECT rowid, * FROM e")[0]));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO e VALUES(5, 'y', 2)"));
            DbHelper.Exec(connection, "DROP TABLE e");
            Assert.Empty(RuleRows(connection));
            DbHelper.Exec(connection, "CREATE TABLE e(a INTEGER PRIMARY KEY, b)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Empty(RuleRows(reopened));
        DbHelper.Exec(reopened, "INSERT INTO e VALUES(9, 'z')");
        Assert.Equal("9|9", string.Join("|", DbHelper.Query(reopened, "SELECT rowid, a FROM e")[0]));
    }

    [Fact]
    public void AttachedAndTempTables_KeepTheirRuleRowInTheirOwnCatalog()
    {
        string auxPath = Path.Combine(_tempDir, "aux.satsavi");
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"ATTACH '{auxPath}' AS aux");
            DbHelper.Exec(connection, "CREATE TABLE aux.d(a INT PRIMARY KEY, b)");
            DbHelper.Exec(connection, "INSERT INTO aux.d VALUES(5, 'x'), ('abc', 'y')");
            DbHelper.Exec(connection, "ALTER TABLE aux.d RENAME TO e");
            DbHelper.Exec(connection, "CREATE TEMP TABLE t(a INT PRIMARY KEY, b)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(5, 'x'), ('abc', 'y')");
            Assert.Equal(["1|5", "2|abc"], DbHelper.Query(connection, "SELECT rowid, a FROM t ORDER BY rowid")
                .ConvertAll(row => string.Join("|", row)));
            Assert.Equal("1", DbHelper.Scalar(connection,
                $"SELECT count(*) FROM temp.satsavi_master WHERE type = '{RuleRowType}' AND name = 't'"));
            Assert.Equal("0", DbHelper.Scalar(connection,
                $"SELECT count(*) FROM main.satsavi_master WHERE type = '{RuleRowType}'"));
            DbHelper.Exec(connection, "DETACH aux");
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        Assert.Equal(IntegerPrimaryKeyRuleFormat, SatsaviFileFormat.Inspect(auxPath).SchemaFormat);
        using SatsaviConnection aux = DbHelper.OpenFile(auxPath);
        Assert.Equal(["e|e|0"], RuleRows(aux));
        Assert.Equal(["1|5", "2|abc"], DbHelper.Query(aux, "SELECT rowid, a FROM e ORDER BY rowid")
            .ConvertAll(row => string.Join("|", row)));
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(aux, "INSERT INTO e VALUES(5, 'z')"));
    }

    [Fact]
    public void ReleasedBaselineFixtureCopy_UpgradesOnlyWhenARuleTableIsAdded()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v1.0", "basic.satsavi");
        byte[] fixtureHash = SHA256.HashData(File.ReadAllBytes(fixture));
        File.Copy(fixture, _path);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE same(a INTEGER PRIMARY KEY)");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }
        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE other(a INT PRIMARY KEY)");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(IntegerPrimaryKeyRuleFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("v1-compatible", DbHelper.Scalar(reopened, "SELECT value FROM fixture_rows WHERE id=1"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal(fixtureHash, SHA256.HashData(File.ReadAllBytes(fixture)));
    }

    private static void AssertLegacyAlias(SatsaviConnection connection)
    {
        Assert.Equal("7|7", string.Join("|", DbHelper.Query(connection, "SELECT rowid, a FROM legacy")[0]));
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO legacy VALUES('abc', 'y')"));
        Assert.Equal("datatype mismatch", error.Message);
    }

    private static List<string> RuleRows(SatsaviConnection connection)
        => DbHelper.Query(connection, $"SELECT name, tbl_name, rootpage FROM satsavi_master WHERE type = '{RuleRowType}'")
            .ConvertAll(row => string.Join("|", row));
}
