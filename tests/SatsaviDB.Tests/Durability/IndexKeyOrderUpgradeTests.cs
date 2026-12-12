using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class IndexKeyOrderUpgradeTests : IDisposable
{
    private const int BaselineFormat = 4;
    private const int CollatedIndexOrderFormat = 7;
    private readonly string _tempDir;
    private readonly string _path;

    public IndexKeyOrderUpgradeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "order.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void CurrentSchemaFormat_IsCollatedIndexOrder()
    {
        Assert.Equal(CollatedIndexOrderFormat, SatsaviFileFormat.CurrentSchemaFormat);
    }

    [Theory]
    [InlineData("REINDEX t")]
    [InlineData("REINDEX t_n")]
    [InlineData("CREATE INDEX t_k ON t(k)")]
    [InlineData("INSERT INTO t VALUES (100, 'q', 1)")]
    public void LegacyFile_KeepsItsFormatAndOrderForOrdinaryWrites(string statement)
    {
        CreateLegacyNocaseFile();
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            AssertLegacyNocaseBehavior(connection);
            DbHelper.Exec(connection, statement);
            AssertLegacyNocaseBehavior(connection);
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertLegacyNocaseBehavior(reopened);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("delete", "CREATE INDEX t_r ON t(n COLLATE RTRIM)")]
    [InlineData("wal", "CREATE INDEX t_r ON t(n COLLATE RTRIM)")]
    [InlineData("delete", "CREATE TABLE extra(a TEXT COLLATE NOCASE UNIQUE)")]
    [InlineData("wal", "REINDEX")]
    [InlineData("delete", "REINDEX")]
    [InlineData("delete", "VACUUM")]
    public void FirstCollatedIndexOrRebuild_RaisesFormatAndRebuildsExistingIndexes(string journalMode, string statement)
    {
        CreateLegacyNocaseFile();
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, statement);
            AssertCollatedNocaseBehavior(connection);
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(CollatedIndexOrderFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertCollatedNocaseBehavior(reopened);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("REINDEX")]
    [InlineData("VACUUM")]
    public void RebuildWithoutIndexes_KeepsBaselineFormat(string statement)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE plain(a INTEGER PRIMARY KEY, b TEXT COLLATE NOCASE)");
            DbHelper.Exec(connection, "INSERT INTO plain VALUES (1, 'x')");
            DbHelper.Exec(connection, statement);
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void RolledBackUpgrade_LeavesLegacyFormatAndOrder()
    {
        CreateLegacyNocaseFile();
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "CREATE INDEX t_r ON t(n COLLATE RTRIM)");
            AssertCollatedNocaseBehavior(connection);
            DbHelper.Exec(connection, "ROLLBACK");
            AssertLegacyNocaseBehavior(connection);
            DbHelper.Exec(connection, "INSERT INTO t VALUES (50, 'zz', 5)");
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertLegacyNocaseBehavior(reopened);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("REINDEX")]
    [InlineData("CREATE INDEX t_r ON t(n COLLATE RTRIM)")]
    public void UpgradeWithCollidingUniqueValues_FailsAndKeepsLegacyFile(string statement)
    {
        CreateLegacyNocaseFile(withCollidingUnique: true);
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM u"));
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO u VALUES (3, 'x')"));
            DbHelper.Exec(connection, "INSERT INTO u VALUES (3, 'y')");
            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, statement));
            Assert.Equal((int)ResultCode.Constraint, error.SatsaviErrorCode);
            Assert.Equal("UNIQUE constraint failed: u.a", error.Message);
            AssertLegacyNocaseBehavior(connection);
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        AssertLegacyNocaseBehavior(reopened);
    }

    [Fact]
    public void OtherConnection_SeesTheNewOrderAfterUpgrade()
    {
        CreateLegacyNocaseFile();
        DbHelper.Exec(Open(out SatsaviConnection first), "PRAGMA journal_mode=wal");
        using (first)
        using (SatsaviConnection second = DbHelper.OpenFile(_path))
        {
            AssertLegacyNocaseBehavior(first);
            DbHelper.Exec(second, "CREATE INDEX t_r ON t(n COLLATE RTRIM)");
            AssertCollatedNocaseBehavior(first);
            DbHelper.Exec(first, "INSERT INTO t VALUES (60, 'Bb', 6)");
            DbHelper.Exec(first, "DELETE FROM t WHERE id = 2");
            Assert.Equal("ok", DbHelper.Scalar(first, "PRAGMA integrity_check"));
            Assert.Equal("ok", DbHelper.Scalar(second, "PRAGMA integrity_check"));
            Assert.Equal(new[] { "1", "60" }, DbHelper.Column(second, "SELECT id FROM t WHERE n = 'bB' ORDER BY id"));
        }
    }

    [Fact]
    public void AttachedLegacyFile_IsUpgradedOnItsOwnHeader()
    {
        CreateLegacyNocaseFile();
        string mainPath = Path.Combine(_tempDir, "main.satsavi");
        using (SatsaviConnection connection = DbHelper.OpenFile(mainPath))
        {
            DbHelper.Exec(connection, "CREATE TABLE m(a TEXT COLLATE BINARY)");
            DbHelper.Exec(connection, "CREATE INDEX m_a ON m(a)");
            DbHelper.Exec(connection, $"ATTACH '{_path}' AS aux");
            Assert.Equal(new[] { "1", "2" }, DbHelper.Column(connection, "SELECT id FROM aux.t WHERE n = 'Bb' ORDER BY id"));
            DbHelper.Exec(connection, "CREATE INDEX aux.t_r ON t(n COLLATE RTRIM)");
            Assert.Equal(new[] { "1", "2" }, DbHelper.Column(connection, "SELECT id FROM aux.t WHERE n = 'Bb' ORDER BY id"));
            Assert.Contains(PlanOf(connection, "SELECT id FROM aux.t WHERE n = 'Bb'"), p => p.Contains("t_n", StringComparison.Ordinal));
            DbHelper.Exec(connection, "INSERT INTO aux.t VALUES (70, 'bB', 7)");
            Assert.Equal(new[] { "1", "2", "70" }, DbHelper.Column(connection, "SELECT id FROM aux.t WHERE n = 'bb' ORDER BY id"));
            DbHelper.Exec(connection, "DETACH aux");
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(mainPath).SchemaFormat);
        Assert.Equal(CollatedIndexOrderFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal(new[] { "1", "2", "70" }, DbHelper.Column(reopened, "SELECT id FROM t WHERE n = 'BB' ORDER BY id"));
    }

    [Fact]
    public void TempTableWithCollatedUniqueConstraint_EnforcesTheCollation()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TEMP TABLE tt(a TEXT COLLATE NOCASE UNIQUE)");
            DbHelper.Exec(connection, "INSERT INTO tt VALUES ('abc')");
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO tt VALUES ('ABC')"));
            Assert.Equal(new[] { "abc" }, DbHelper.Column(connection, "SELECT a FROM tt WHERE a = 'ABC'"));
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
    }

    [Fact]
    public void IntegrityCheck_ReportsAnIndexOutOfOrderForItsCollation()
    {
        CreateLegacyNocaseFile();
        WriteSchemaFormat(CollatedIndexOrderFormat);

        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        string? result = DbHelper.Scalar(connection, "PRAGMA integrity_check");
        Assert.Contains("\"t_n\"", result, StringComparison.Ordinal);
        Assert.Contains("out of order", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasedBaselineFixtureCopy_UpgradesOnlyOnFullReindex()
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v1.0", "basic.satsavi");
        byte[] fixtureHash = SHA256.HashData(File.ReadAllBytes(fixture));
        File.Copy(fixture, _path);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "INSERT INTO fixture_rows VALUES(2, 'second')");
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }
        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);

        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "REINDEX");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        }

        Assert.Equal(CollatedIndexOrderFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("v1-compatible", DbHelper.Scalar(reopened, "SELECT value FROM fixture_rows WHERE id=1"));
        Assert.Equal("second", DbHelper.Scalar(reopened, "SELECT value FROM fixture_rows WHERE id=2"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal(fixtureHash, SHA256.HashData(File.ReadAllBytes(fixture)));
    }

    [Fact]
    public void FormatAboveCurrent_IsRefused()
    {
        CreateLegacyNocaseFile();
        WriteSchemaFormat(CollatedIndexOrderFormat + 1);

        Assert.Throws<SatsaviException>(() => DbHelper.OpenFile(_path).Dispose());
        var error = Assert.Throws<SatsaviException>(() => SatsaviFileFormat.Inspect(_path));
        Assert.Equal((int)ResultCode.NotADb, error.SatsaviErrorCode);
    }

    internal static void CreateLegacyNocaseFile(string path, bool withCollidingUnique = false)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(path))
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=delete");
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, n TEXT COLLATE BINARY, k INTEGER)");
            DbHelper.Exec(connection, "CREATE INDEX t_n ON t(n)");
            DbHelper.Exec(connection, "CREATE INDEX t_kn ON t(k, n)");
            DbHelper.Exec(connection, "CREATE TABLE big(id INTEGER PRIMARY KEY, v)");
            DbHelper.Exec(connection, "CREATE INDEX big_v ON big(v)");
            DbHelper.Exec(connection,
                "INSERT INTO t VALUES (1, 'bb', 1), (2, 'BB', 2), (3, 'aa', 1), (4, 'AA', 2), (5, 'cc', 1), (6, NULL, 2)");
            DbHelper.Exec(connection,
                "INSERT INTO big VALUES (1, 9007199254740993), (2, 9007199254740992.0), (3, 9007199254740992), (4, 1)");
            for (int i = 0; i < 300; i++)
                DbHelper.Exec(connection, $"INSERT INTO t VALUES ({1000 + i}, '{(char)('a' + i % 26)}{(char)('A' + i % 7)}{i}', {i % 5})");
            if (withCollidingUnique)
            {
                DbHelper.Exec(connection, "CREATE TABLE u(id INTEGER PRIMARY KEY, a TEXT COLLATE BINARY UNIQUE)");
                DbHelper.Exec(connection, "INSERT INTO u VALUES (1, 'x'), (2, 'X')");
            }
        }

        Assert.Equal(BaselineFormat, SatsaviFileFormat.Inspect(path).SchemaFormat);
        byte[] bytes = File.ReadAllBytes(path);
        byte[] from = Encoding.ASCII.GetBytes("COLLATE BINARY");
        byte[] to = Encoding.ASCII.GetBytes("COLLATE NOCASE");
        int replaced = 0;
        for (int i = 0; i <= bytes.Length - from.Length; i++)
        {
            if (!bytes.AsSpan(i, from.Length).SequenceEqual(from))
                continue;
            to.CopyTo(bytes, i);
            replaced++;
        }
        Assert.Equal(withCollidingUnique ? 2 : 1, replaced);
        File.WriteAllBytes(path, bytes);
    }

    internal static void AssertLegacyNocaseBehavior(SatsaviConnection connection)
    {
        Assert.Equal(new[] { "1", "2" }, DbHelper.Column(connection, "SELECT id FROM t WHERE n = 'Bb' ORDER BY id"));
        Assert.Equal(new[] { "2" }, DbHelper.Column(connection, "SELECT id FROM t WHERE k = 2 AND n = 'bB' ORDER BY id"));
        Assert.DoesNotContain(PlanOf(connection, "SELECT id FROM t WHERE n = 'Bb'"), p => p.Contains("t_n", StringComparison.Ordinal));
        Assert.DoesNotContain(PlanOf(connection, "SELECT id FROM big WHERE v = 9007199254740993"),
            p => p.Contains("big_v", StringComparison.Ordinal));
        Assert.Equal(new[] { "1" }, DbHelper.Column(connection, "SELECT id FROM big WHERE v = 9007199254740993"));
    }

    internal static void AssertCollatedNocaseBehavior(SatsaviConnection connection)
    {
        Assert.Equal(new[] { "1", "2" }, DbHelper.Column(connection, "SELECT id FROM t WHERE n = 'Bb' ORDER BY id"));
        Assert.Equal(new[] { "2" }, DbHelper.Column(connection, "SELECT id FROM t WHERE k = 2 AND n = 'bB' ORDER BY id"));
        Assert.Equal(new[] { "aa", "AA", "bb", "BB", "cc" },
            DbHelper.Column(connection, "SELECT n FROM t WHERE id < 10 AND n IS NOT NULL ORDER BY n, id"));
        Assert.Contains(PlanOf(connection, "SELECT id FROM t WHERE n = 'Bb'"), p => p.Contains("t_n", StringComparison.Ordinal));
        Assert.Contains(PlanOf(connection, "SELECT id FROM big WHERE v = 9007199254740993"),
            p => p.Contains("big_v", StringComparison.Ordinal));
        Assert.Equal(new[] { "1" }, DbHelper.Column(connection, "SELECT id FROM big WHERE v = 9007199254740993"));
        Assert.Equal(new[] { "2", "3" }, DbHelper.Column(connection, "SELECT id FROM big WHERE v = 9007199254740992 ORDER BY id"));
    }

    private static List<string> PlanOf(SatsaviConnection connection, string sql)
        => DbHelper.Column(connection, "EXPLAIN QUERY PLAN " + sql, col: 3);

    private void CreateLegacyNocaseFile(bool withCollidingUnique = false)
        => CreateLegacyNocaseFile(_path, withCollidingUnique);

    private SatsaviConnection Open(out SatsaviConnection connection)
    {
        connection = DbHelper.OpenFile(_path);
        return connection;
    }

    private void WriteSchemaFormat(int format)
    {
        using var file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite);
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, (uint)format);
        file.Position = DbHeader.SchemaFormatOffset;
        file.Write(value);
    }
}
