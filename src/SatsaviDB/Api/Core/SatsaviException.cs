namespace SatsaviDB;

public sealed class SatsaviException : Exception
{
    public int SatsaviErrorCode { get; }
    public int SatsaviExtendedErrorCode { get; }

    public ResultCode ResultCode => ExtendedResultCode.Primary(
        SatsaviExtendedErrorCode != 0 ? SatsaviExtendedErrorCode : SatsaviErrorCode);

    public string? Operation { get; }

    public string? DatabasePath { get; }

    public int NativeErrorCode { get; }

    public bool IsTransient => ResultCode is global::SatsaviDB.ResultCode.Busy
        or global::SatsaviDB.ResultCode.Locked;

    public SatsaviException(string message, int errorCode = 1, int extendedCode = 0)
        : this(message, errorCode, extendedCode, null)
    {
    }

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

    public SatsaviException(string message, ResultCode rc)
        : this(message, (int)rc) { }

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

