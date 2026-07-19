namespace SatsaviDB;

/// <summary>
/// Represents satsavi exception.
/// </summary>
public sealed class SatsaviException : Exception
{
    /// <summary>
    /// Gets satsavi error code.
    /// </summary>
    public int SatsaviErrorCode { get; }
    /// <summary>
    /// Gets satsavi extended error code.
    /// </summary>
    public int SatsaviExtendedErrorCode { get; }

    /// <summary>Gets the strongly typed primary result code.</summary>
    public ResultCode ResultCode => ExtendedResultCode.Primary(
        SatsaviExtendedErrorCode != 0 ? SatsaviExtendedErrorCode : SatsaviErrorCode);

    /// <summary>Gets the database operation that failed, when available.</summary>
    public string? Operation { get; }

    /// <summary>Gets the database path associated with the failure, when available.</summary>
    public string? DatabasePath { get; }

    /// <summary>Gets the implementation-specific native/VFS error code, when available.</summary>
    public int NativeErrorCode { get; }

    /// <summary>Gets whether retrying after external state changes may succeed.</summary>
    public bool IsTransient => ResultCode is global::SatsaviDB.ResultCode.Busy
        or global::SatsaviDB.ResultCode.Locked;

    /// <summary>
    /// Initializes a new instance of the satsavi exception type.
    /// </summary>
    public SatsaviException(string message, int errorCode = 1, int extendedCode = 0)
        : this(message, errorCode, extendedCode, null)
    {
    }

    /// <summary>
    /// Initializes a database exception while preserving the underlying cause.
    /// </summary>
    public SatsaviException(string message, int errorCode, int extendedCode,
        Exception? innerException)
        : this(message, errorCode, extendedCode, innerException, null, null, 0)
    {
    }

    internal SatsaviException(string message, int errorCode, int extendedCode,
        Exception? innerException, string? operation, string? databasePath,
        int nativeErrorCode)
        : base(message, innerException)
    {
        SatsaviErrorCode = errorCode;
        SatsaviExtendedErrorCode = extendedCode;
        Operation = operation;
        DatabasePath = databasePath;
        NativeErrorCode = nativeErrorCode;
    }

    /// <summary>
    /// Initializes a new instance of the satsavi exception type.
    /// </summary>
    public SatsaviException(string message, ResultCode rc)
        : this(message, (int)rc) { }

    /// <summary>
    /// Performs the from result code operation.
    /// </summary>
    public static SatsaviException FromResultCode(ResultCode rc, string? context = null)
    {
        var msg = context != null ? $"{context}: {rc}" : rc.ToString();
        return new SatsaviException(msg, rc);
    }
}

internal static class SatsaviErrorHandling
{
    internal static bool IsCritical(Exception exception) => exception is
        OutOfMemoryException or StackOverflowException or AccessViolationException or
        AppDomainUnloadedException or BadImageFormatException;
}

