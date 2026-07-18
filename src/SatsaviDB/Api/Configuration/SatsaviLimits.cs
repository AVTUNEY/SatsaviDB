namespace SatsaviDB;

/// <summary>
/// Represents satsavi limits.
/// </summary>
public static class SatsaviLimits
{
    /// <summary>
    /// Gets max length.
    /// </summary>
    public const int MaxLength = 1_000_000_000;

    /// <summary>
    /// Gets max column.
    /// </summary>
    public const int MaxColumn = 2_000;

    /// <summary>
    /// Gets max sql length.
    /// </summary>
    public const int MaxSqlLength = 1_000_000_000;

    /// <summary>
    /// Gets max expr depth.
    /// </summary>
    public const int MaxExprDepth = 1_000;

    /// <summary>
    /// Gets max parser depth.
    /// </summary>
    public const int MaxParserDepth = 2_500;

    /// <summary>
    /// Gets max compound select.
    /// </summary>
    public const int MaxCompoundSelect = 500;

    /// <summary>
    /// Gets max vdbe op.
    /// </summary>
    public const int MaxVdbeOp = 250_000_000;

    /// <summary>
    /// Gets max function arg.
    /// </summary>
    public const int MaxFunctionArg = 1_000;

    /// <summary>
    /// Gets default cache size.
    /// </summary>
    public const int DefaultCacheSize = -2_000;

    /// <summary>
    /// Gets max attached.
    /// </summary>
    public const int MaxAttached = 10;

    /// <summary>
    /// Gets max page size.
    /// </summary>
    public const int MaxPageSize = 65_536;

    /// <summary>
    /// Gets default page size.
    /// </summary>
    public const int DefaultPageSize = 4_096;

    /// <summary>
    /// Gets max page count.
    /// </summary>
    public const uint MaxPageCount = 0xFFFFFFFE;

    /// <summary>
    /// Gets max trigger depth.
    /// </summary>
    public const int MaxTriggerDepth = 1_000;

    /// <summary>
    /// Gets max worker threads.
    /// </summary>
    public const int MaxWorkerThreads = 8;

    /// <summary>
    /// Gets default wal auto checkpoint.
    /// </summary>
    public const int DefaultWalAutoCheckpoint = 1_000;

    /// <summary>
    /// Gets default wal max frames.
    /// </summary>
    public const int DefaultWalMaxFrames = 8_192;

    /// <summary>
    /// Gets min page size.
    /// </summary>
    public const int MinPageSize = 512;

    /// <summary>
    /// Gets max like pattern length.
    /// </summary>
    public const int MaxLikePatternLength = 50_000;

    /// <summary>
    /// Gets max variable number.
    /// </summary>
    public const int MaxVariableNumber = 32_766;

    /// <summary>
    /// Gets max select depth.
    /// </summary>
    public const int MaxSelectDepth = 2_500;

    /// <summary>
    /// Gets default mmap size.
    /// </summary>
    public const long DefaultMmapSize = 0;

    /// <summary>
    /// Gets max mmap size.
    /// </summary>
    public const long MaxMmapSize = 0x7fff0000;

    /// <summary>
    /// Gets default lookaside size.
    /// </summary>
    public const int DefaultLookasideSize = 1_200;
    /// <summary>
    /// Gets default lookaside slots.
    /// </summary>
    public const int DefaultLookasideSlots = 40;
}
