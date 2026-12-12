using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class IndexKeyOrderUpgradeCrashTests : IDisposable
{
    private const int BaselineFormat = 4;
    private const int CollatedIndexOrderFormat = 7;
    private const string UpgradeStatement = "CREATE INDEX t_r ON t(n COLLATE RTRIM)";
    private readonly string _tempDir;
    private readonly string _path;

    public IndexKeyOrderUpgradeCrashTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "crash.satsavi");
    }

    public void Dispose()
    {
        PagerCrashInjection.Clear();
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Theory]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalHeaderWrite, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalRecordWrite, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalRecordWrite, 6, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalSync, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, 6, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabaseSync, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.BeforeJournalDelete, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalDelete, 1, true)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameHeaderWrite, 1, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameDataWrite, 1, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameDataWrite, 6, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalSync, 1, true)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalIndexStagedHeaderWrite, 1, null)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalIndexPublishedHeaderWrite, 1, null)]
    public void CrashDuringUpgrade_RecoversEitherTheLegacyOrTheUpgradedFile(
        string journalMode, int crashPointValue, int hit, bool? committed)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        IndexKeyOrderUpgradeTests.CreateLegacyNocaseFile(_path);
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        SatsaviConnection? recovered = null;
        try
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            int hits = 0;
            PagerCrashInjection.Configure(point => point == crashPoint && ++hits == hit);
            var error = Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(connection, UpgradeStatement));
            Assert.Equal(crashPoint, error.Point);
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();

            recovered = new SatsaviConnection(_path) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            bool upgraded = DbHelper.Scalar(recovered, "SELECT count(*) FROM satsavi_master WHERE name = 't_r'") == "1";
            if (committed != null)
                Assert.Equal(committed.Value, upgraded);
            if (upgraded)
                IndexKeyOrderUpgradeTests.AssertCollatedNocaseBehavior(recovered);
            else
                IndexKeyOrderUpgradeTests.AssertLegacyNocaseBehavior(recovered);
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
            recovered.Checkpoint(SatsaviCheckpointMode.Truncate);
            recovered.Dispose();
            recovered = null;

            if (journalMode == "delete")
                Assert.Equal(upgraded ? CollatedIndexOrderFormat : BaselineFormat, SatsaviFileFormat.Inspect(_path).SchemaFormat);
            using SatsaviConnection reopened = DbHelper.OpenFile(_path);
            DbHelper.Exec(reopened, UpgradeStatement.Replace("CREATE INDEX", "CREATE INDEX IF NOT EXISTS", StringComparison.Ordinal));
            IndexKeyOrderUpgradeTests.AssertCollatedNocaseBehavior(reopened);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { connection.Dispose(); }
            catch (Exception exception) when (exception is SatsaviException or InvalidOperationException or ObjectDisposedException)
            {
            }
        }
    }
}
