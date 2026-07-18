namespace SatsaviDB;

/// <summary>
/// Represents total bytes.
/// </summary>
public readonly record struct SatsaviBackupProgress(long BytesCopied, long TotalBytes)
{
    /// <summary>
    /// Gets fraction complete.
    /// </summary>
    public double FractionComplete => TotalBytes == 0 ? 1 : (double)BytesCopied / TotalBytes;
}
