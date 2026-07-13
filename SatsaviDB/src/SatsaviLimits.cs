namespace SatsaviDB;

public static class SatsaviLimits
{
    public const int MaxLength = 1_000_000_000;

    public const int MaxColumn = 2_000;

    public const int MaxSqlLength = 1_000_000_000;

    public const int MaxExprDepth = 1_000;

    public const int MaxParserDepth = 2_500;

    public const int MaxCompoundSelect = 500;

    public const int MaxVdbeOp = 250_000_000;

    public const int MaxFunctionArg = 1_000;

    public const int DefaultCacheSize = -2_000;

    public const int MaxAttached = 10;

    public const int MaxPageSize = 65_536;

    public const int DefaultPageSize = 4_096;

    public const uint MaxPageCount = 0xFFFFFFFE;

    public const int MaxTriggerDepth = 1_000;

    public const int MaxWorkerThreads = 8;

    public const int DefaultWalAutoCheckpoint = 1_000;

    public const int DefaultWalMaxFrames = 8_192;

    public const int MinPageSize = 512;

    public const int MaxLikePatternLength = 50_000;

    public const int MaxVariableNumber = 32_766;

    public const int MaxSelectDepth = 2_500;

    public const long DefaultMmapSize = 0;

    public const long MaxMmapSize = 0x7fff0000;

    public const int DefaultLookasideSize = 1_200;
    public const int DefaultLookasideSlots = 40;
}
