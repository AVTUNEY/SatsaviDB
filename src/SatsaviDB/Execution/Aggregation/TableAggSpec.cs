using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal sealed class TableAggFuncSpec
{
    public required SatsaviAggFastKind FastKind { get; init; }
    public required int ArgCount { get; init; }
    public required int ColumnIndex { get; init; }
    public required int ArgSlot { get; init; }
    public required int ResultColumnIndex { get; init; }
}

internal sealed class TableAggSpec
{
    public required TableAggFuncSpec[] Functions { get; init; }
    public required int[] ColumnIndexes { get; init; }
    public int FilterColumnIndex { get; init; } = -1;
    public TableAggFilterOp FilterOp { get; init; }
    public long FilterInt64 { get; init; }
}

internal enum TableAggFilterOp : byte
{
    None,
    Equal,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
}
