namespace SatsaviDB.IO;

/// <summary>
/// Defines the process-level services used to open and manage database files.
/// </summary>
/// <remarks>
/// Implementations may be called by multiple connections concurrently and must
/// define thread-safe behavior for shared state. Methods report storage failures
/// through <see cref="ResultCode"/> rather than throwing for ordinary I/O errors.
/// Buffers supplied by callers are valid only for the duration of each call.
/// </remarks>
public interface IVirtualFileSystem
{

    /// <summary>
    /// Gets the unique registry name of this implementation.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets the maximum supported normalized path length.
    /// </summary>
    int MaxPathLength { get; }

    /// <summary>
    /// Opens a file and reports the flags actually granted by the implementation.
    /// </summary>
    /// <remarks>
    /// Return <see cref="ResultCode.OK"/> only with a non-null file. Do not
    /// create a missing named path unless <see cref="OpenFlags.Create"/> is set.
    /// </remarks>
    ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut);

    /// <summary>
    /// Deletes a file and optionally synchronizes its containing directory.
    /// </summary>
    ResultCode Delete(string path, bool syncDir);

    /// <summary>
    /// Tests a path for the requested access condition.
    /// </summary>
    ResultCode Access(string path, AccessType access, out bool result);

    /// <summary>
    /// Resolves a path to the implementation's canonical absolute form.
    /// </summary>
    ResultCode FullPathname(string path, out string fullPath);

    /// <summary>
    /// Fills the caller-provided buffer with random bytes.
    /// </summary>
    ResultCode Randomness(Span<byte> buf);

    /// <summary>
    /// Blocks for at least the requested number of microseconds when supported.
    /// </summary>
    int Sleep(int microseconds);

    /// <summary>
    /// Gets the current Unix time in milliseconds.
    /// </summary>
    ResultCode CurrentTimeInt64(out long unixMs);

    /// <summary>
    /// Gets the implementation-specific code for the most recent VFS error.
    /// </summary>
    int GetLastError();
}

