namespace SatsaviDB;

public readonly record struct SatsaviBackupProgress(long BytesCopied, long TotalBytes)
{
    public double FractionComplete => TotalBytes == 0 ? 1 : (double)BytesCopied / TotalBytes;
}
