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

    /// <summary>
    /// Initializes a new instance of the satsavi exception type.
    /// </summary>
    public SatsaviException(string message, int errorCode = 1, int extendedCode = 0)
        : base(message)
    {
        SatsaviErrorCode = errorCode;
        SatsaviExtendedErrorCode = extendedCode;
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

