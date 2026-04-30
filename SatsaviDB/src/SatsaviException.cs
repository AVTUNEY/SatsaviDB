namespace SatsaviDB;

public sealed class SatsaviException : Exception
{
    public int SatsaviErrorCode { get; }
    public int SatsaviExtendedErrorCode { get; }

    public SatsaviException(string message, int errorCode = 1, int extendedCode = 0)
        : base(message)
    {
        SatsaviErrorCode = errorCode;
        SatsaviExtendedErrorCode = extendedCode;
    }

    public SatsaviException(string message, ResultCode rc)
        : this(message, (int)rc) { }

    public static SatsaviException FromResultCode(ResultCode rc, string? context = null)
    {
        var msg = context != null ? $"{context}: {rc}" : rc.ToString();
        return new SatsaviException(msg, rc);
    }
}

