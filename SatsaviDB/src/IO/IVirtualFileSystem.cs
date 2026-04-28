namespace SatsaviDB.IO;


public interface IVirtualFileSystem
{

    string Name { get; }


    int MaxPathLength { get; }


    ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut);


    ResultCode Delete(string path, bool syncDir);


    ResultCode Access(string path, AccessType access, out bool result);


    ResultCode FullPathname(string path, out string fullPath);


    ResultCode Randomness(Span<byte> buf);


    int Sleep(int microseconds);


    ResultCode CurrentTimeInt64(out long unixMs);


    int GetLastError();
}
