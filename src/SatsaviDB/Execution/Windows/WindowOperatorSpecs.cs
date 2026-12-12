using SatsaviDB.Compiler;
using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal static class WindowRowRegisters
{
    public const int Row = 0;
    public const int PartitionStart = 1;
    public const int PartitionLast = 2;
    public const int PeerStart = 3;
    public const int PeerLast = 4;
    public const int PeerOrdinal = 5;
    public const int Count = 6;
}

internal static class WindowFrameRegisters
{
    public const int Start = 0;
    public const int Last = 1;
    public const int ExcludedStart = 2;
    public const int ExcludedLast = 3;
    public const int KeptRow = 4;
    public const int TrackedPartition = 5;
    public const int StartOrdinal = 6;
    public const int StartRow = 7;
    public const int LastOrdinal = 8;
    public const int LastRow = 9;
    public const int Count = 10;
}

internal static class WindowAggregateRegisters
{
    public const int TrackedPartition = 0;
    public const int SteppedThrough = 1;
    public const int RemovedThrough = 2;
    public const int FrameStart = 3;
    public const int FrameLast = 4;
    public const int Count = 5;
}

internal sealed class WindowRowSpec
{
    public required int PartitionKeyCount { get; init; }
    public required int KeyCount { get; init; }
    public required bool TracksPeers { get; init; }
}

internal sealed class WindowFrameSpec
{
    public required WindowFrameType Type { get; init; }
    public required WindowFrameBound Start { get; init; }
    public required WindowFrameBound End { get; init; }
    public required int StartOffsetReg { get; init; }
    public required int EndOffsetReg { get; init; }
    public required WindowFrameExclusion Exclusion { get; init; }
    public required int RowBase { get; init; }
    public required int PartitionKeyCount { get; init; }
    public required int KeyCount { get; init; }
    public required bool RangeDescending { get; init; }
    public required bool RangeNullsFirst { get; init; }
}

internal sealed class WindowAggregateSpec
{
    public required FuncDef Function { get; init; }
    public required int[] Arguments { get; init; }
    public required int FilterColumn { get; init; }
    public required int RowBase { get; init; }
    public required int FrameBase { get; init; }
    public required int StateBase { get; init; }
    public required bool StartsAfterCurrentRow { get; init; }
    public required bool StartsAtPartition { get; init; }
    public required bool HasExclusion { get; init; }
    public required bool PrefersLastOfEqualValues { get; init; }
}

internal enum WindowValueKind : byte
{
    RowNumber,
    Rank,
    DenseRank,
    PercentRank,
    CumeDist,
    Ntile,
    Lag,
    Lead,
    FirstValue,
    LastValue,
    NthValue,
}

internal sealed class WindowValueSpec
{
    public required WindowValueKind Kind { get; init; }
    public required int[] Arguments { get; init; }
    public required int RowBase { get; init; }
    public required int FrameBase { get; init; }
}
