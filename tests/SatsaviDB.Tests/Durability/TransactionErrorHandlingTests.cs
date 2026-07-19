using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class TransactionErrorHandlingTests
{
    [Fact]
    public void CommitFailureWithSuccessfulRollback_PreservesOriginalErrorAndConnection()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "commit-failure.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection? connection = null;

        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            connection.ExecuteNonQuery("PRAGMA journal_mode=DELETE");
            connection.ExecuteNonQuery("CREATE TABLE items(id INTEGER PRIMARY KEY, value TEXT)");
            connection.ExecuteNonQuery("INSERT INTO items VALUES (1, 'original')");

            var transaction = connection.BeginTransaction();
            connection.ExecuteNonQuery("UPDATE items SET value='uncommitted' WHERE id=1");
            vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                FileRole: FaultFileRole.MainJournal,
                ResultCode: ResultCode.IoErr));

            var failure = Assert.Throws<SatsaviException>(transaction.Commit);

            Assert.Equal(ResultCode.IoErr, failure.ResultCode);
            Assert.Equal("commit", failure.Operation);
            Assert.False(transaction.IsActive);
            Assert.False(connection.IsPoisoned);
            Assert.Equal("original", DbHelper.Scalar(connection,
                "SELECT value FROM items WHERE id=1"));
            Assert.Equal("1", DbHelper.Scalar(connection,
                "SELECT COUNT(*) FROM items"));
        }
        finally
        {
            vfs.Disarm();
            connection?.Dispose();
            SatsaviConnection.VirtualFileSystemFactory = null;
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ExplicitRollbackFailure_IsReportedAndPoisonsConnection()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "rollback-failure.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection? connection = null;

        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            var diagnostics = new List<SatsaviDiagnosticEvent>();
            connection.DiagnosticListener = diagnostics.Add;
            connection.Open();
            connection.ExecuteNonQuery("PRAGMA journal_mode=DELETE");
            connection.ExecuteNonQuery("CREATE TABLE items(id INTEGER PRIMARY KEY, value TEXT)");

            var transaction = connection.BeginTransaction();
            connection.ExecuteNonQuery("INSERT INTO items VALUES (1, 'uncommitted')");
            vfs.Arm(new FaultIoRule(FaultIoOperation.Delete,
                FileRole: FaultFileRole.MainJournal,
                ResultCode: ResultCode.IoErr));

            var failure = Assert.Throws<SatsaviException>(transaction.Rollback);

            Assert.Equal(ResultCode.IoErr, failure.ResultCode);
            Assert.Equal("rollback", failure.Operation);
            Assert.Equal(path, failure.DatabasePath);
            Assert.False(failure.IsTransient);
            Assert.False(transaction.IsActive);
            Assert.True(connection.IsPoisoned);
            Assert.Contains(diagnostics, static item =>
                item.Kind == SatsaviDiagnosticKind.OperationFailed &&
                item.Operation == "rollback" &&
                item.ErrorCode == ResultCode.IoErr);
            Assert.Contains(diagnostics, static item =>
                item.Kind == SatsaviDiagnosticKind.ConnectionPoisoned);

            var poisoned = Assert.Throws<SatsaviException>(() =>
                connection.ExecuteNonQuery("SELECT 1"));
            Assert.Equal(ResultCode.Abort, poisoned.ResultCode);
            Assert.Equal(ExtendedResultCode.AbortRollback,
                poisoned.SatsaviExtendedErrorCode);
            Assert.Same(failure, poisoned.InnerException);
        }
        finally
        {
            vfs.Disarm();
            connection?.Dispose();
            SatsaviConnection.VirtualFileSystemFactory = null;
        }

        try
        {
            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            Assert.Equal("0", DbHelper.Scalar(reopened,
                "SELECT COUNT(*) FROM items"));
            Assert.Equal("ok", DbHelper.Scalar(reopened,
                "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void DisposeRollbackFailure_IsSuppressedDiagnosedAndReleasesDatabase()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "dispose-failure.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection? connection = null;

        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            var diagnostics = new List<SatsaviDiagnosticEvent>();
            connection.DiagnosticListener = diagnostics.Add;
            connection.Open();
            connection.ExecuteNonQuery("PRAGMA journal_mode=DELETE");
            connection.ExecuteNonQuery("CREATE TABLE items(id INTEGER PRIMARY KEY)");
            var transaction = connection.BeginTransaction();
            connection.ExecuteNonQuery("INSERT INTO items VALUES (1)");
            vfs.Arm(new FaultIoRule(FaultIoOperation.Delete,
                FileRole: FaultFileRole.MainJournal,
                ResultCode: ResultCode.IoErr));

            transaction.Dispose();

            Assert.False(transaction.IsActive);
            Assert.True(connection.IsPoisoned);
            Assert.Contains(diagnostics, static item =>
                item.Kind == SatsaviDiagnosticKind.CleanupFailed &&
                item.Operation == "transaction-dispose-rollback");

            vfs.Disarm();
            connection.Dispose();
            connection = null;
            SatsaviConnection.VirtualFileSystemFactory = null;

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            Assert.Equal("ok", DbHelper.Scalar(reopened,
                "PRAGMA integrity_check"));
        }
        finally
        {
            vfs.Disarm();
            connection?.Dispose();
            SatsaviConnection.VirtualFileSystemFactory = null;
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_TransactionErrors_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
