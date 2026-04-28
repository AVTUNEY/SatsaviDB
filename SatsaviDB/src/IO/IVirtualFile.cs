namespace SatsaviDB.IO;


public interface IVirtualFile : IDisposable
{


    ResultCode Read(Span<byte> buf, int count, long offset);


    ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset);


    ResultCode Truncate(long size);


    ResultCode Sync(SyncFlags flags);


    ResultCode FileSize(out long size);


    ResultCode Lock(LockType lockType);


    ResultCode Unlock(LockType lockType);


    ResultCode CheckReservedLock(out bool reserved);


    ResultCode FileControl(int op, object? arg);


    int SectorSize { get; }


    DeviceCharacteristics DeviceCharacteristics { get; }


    ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory);


    ResultCode ShmLock(int offset, int count, ShmLockFlags flags);


    void ShmBarrier();


    ResultCode ShmUnmap(bool deleteFlag);


    ResultCode Fetch(long offset, int count, out Memory<byte> memory);


    ResultCode Unfetch(long offset, Memory<byte> memory);
}


[Flags]
public enum ShmLockFlags : int
{
    Unlock = 1,
    Shared = 2,
    Exclusive = 4,
    NoBlock = 8,
}
