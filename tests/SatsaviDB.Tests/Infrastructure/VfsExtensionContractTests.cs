using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class VfsExtensionContractTests
{
    [Fact]
    public void ThirdPartyOpenFailure_PropagatesAsDatabaseResultCode()
    {
        Func<string, IVirtualFileSystem>? previous = SatsaviConnection.VirtualFileSystemFactory;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = static _ => new OpenFailureVfs();
            using var connection = new SatsaviConnection("third-party-open-failure.satsavi");

            SatsaviException exception = Assert.Throws<SatsaviException>(connection.Open);

            Assert.Equal((int)ResultCode.CantOpen, exception.SatsaviErrorCode);
            Assert.Equal(ResultCode.CantOpen, exception.ResultCode);
            Assert.Equal("open", exception.Operation);
            Assert.Equal("third-party-open-failure.satsavi", exception.DatabasePath);
            Assert.Equal(731, exception.NativeErrorCode);
            Assert.False(exception.IsTransient);
            Assert.False(connection.IsOpen);
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = previous;
        }
    }

    [Fact]
    public void NamedMemoryStore_IsReleasedAfterLastHandleCloses()
    {
        string path = $"/vfs-contract-{Guid.NewGuid():N}";
        MemoryVfs vfs = MemoryVfs.Instance;
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create, out var file, out _));
            Assert.NotNull(file);
            Assert.Equal(ResultCode.OK, vfs.Access(path, AccessType.Exists, out bool exists));
            Assert.True(exists);

            file!.Dispose();

            Assert.Equal(ResultCode.OK, vfs.Access(path, AccessType.Exists, out exists));
            Assert.False(exists);
        }
        finally
        {
            _ = vfs.Delete(path, syncDir: false);
        }
    }

    [Fact]
    public void NamedMemoryStore_AllowsOnlyOneReservedLock()
    {
        string path = $"/vfs-lock-{Guid.NewGuid():N}";
        MemoryVfs vfs = MemoryVfs.Instance;
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create, out var first, out _));
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite, out var second, out _));
            using (first)
            using (second)
            {
                Assert.Equal(ResultCode.OK, first!.Lock(LockType.Shared));
                Assert.Equal(ResultCode.OK, second!.Lock(LockType.Shared));
                Assert.Equal(ResultCode.OK, first.Lock(LockType.Reserved));
                Assert.Equal(ResultCode.OK, second.CheckReservedLock(out bool reserved));
                Assert.True(reserved);
                Assert.Equal(ResultCode.Busy, second.Lock(LockType.Reserved));
            }
        }
        finally
        {
            _ = vfs.Delete(path, syncDir: false);
        }
    }

    [Fact]
    public void MemoryShortRead_ClearsUnreadTailAndReturnsExtendedCode()
    {
        Assert.Equal(ResultCode.OK, MemoryVfs.Instance.Open(null,
            OpenFlags.ReadWrite | OpenFlags.Create, out var file, out _));
        using (file)
        {
            Assert.Equal(ResultCode.OK, file!.Write([1, 2, 3], 3, 0));
            byte[] destination = [9, 9, 9, 9, 9, 9];

            ResultCode result = file.Read(destination, destination.Length, 0);

            Assert.Equal((ResultCode)ExtendedResultCode.IoErrShortRead, result);
            Assert.Equal(new byte[] { 1, 2, 3, 0, 0, 0 }, destination);
        }
    }

    [Fact]
    public void CountingVfs_RejectsNullDependenciesAtConstruction()
    {
        Assert.Equal("inner", Assert.Throws<ArgumentNullException>(
            () => new CountingVfs(null!, new CountingVfsMetrics())).ParamName);
        Assert.Equal("metrics", Assert.Throws<ArgumentNullException>(
            () => new CountingVfs(MemoryVfs.Instance, null!)).ParamName);
    }

    [Fact]
    public void CountingSnapshotDifference_PreservesAbsoluteMaximumFileSize()
    {
        var before = new CountingVfsSnapshot { WriteCalls = 5, MaxObservedFileSize = 4_096 };
        var after = new CountingVfsSnapshot { WriteCalls = 8, MaxObservedFileSize = 16_384 };

        CountingVfsSnapshot difference = after - before;

        Assert.Equal(3, difference.WriteCalls);
        Assert.Equal(16_384, difference.MaxObservedFileSize);
    }

    [Fact]
    public void ReadOnlyOpenOfMissingFile_ReturnsCantOpenWithoutCreatingFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_VfsContract_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "missing.satsavi");
        Directory.CreateDirectory(directory);
        try
        {
            var vfs = new DefaultVfs();
            ResultCode result = vfs.Open(path, OpenFlags.ReadOnly, out var file, out _);

            Assert.Equal(ResultCode.CantOpen, result);
            Assert.Null(file);
            Assert.False(File.Exists(path));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private sealed class OpenFailureVfs : IVirtualFileSystem
    {
        public string Name => "contract-open-failure";
        public int MaxPathLength => 4096;

        public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file,
            out OpenFlags flagsOut)
        {
            file = null;
            flagsOut = 0;
            return ResultCode.CantOpen;
        }

        public ResultCode Delete(string path, bool syncDir) => ResultCode.OK;
        public ResultCode Access(string path, AccessType access, out bool result)
        {
            result = false;
            return ResultCode.OK;
        }

        public ResultCode FullPathname(string path, out string fullPath)
        {
            fullPath = path;
            return ResultCode.OK;
        }

        public ResultCode Randomness(Span<byte> buf) => ResultCode.OK;
        public int Sleep(int microseconds) => microseconds;
        public ResultCode CurrentTimeInt64(out long unixMs)
        {
            unixMs = 0;
            return ResultCode.OK;
        }

        public int GetLastError() => 731;
    }
}
