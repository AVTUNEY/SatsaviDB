using SatsaviDB.Functions;

namespace SatsaviDB.Vdbe;

public sealed class TableAggFuncSpec
{
    public required SatsaviAggFastKind FastKind { get; init; }
    public required int ArgCount { get; init; }
    public required int ColumnIndex { get; init; }
    public required int ArgSlot { get; init; }
    public required int ResultColumnIndex { get; init; }
}

public sealed class TableAggSpec
{
    public required TableAggFuncSpec[] Functions { get; init; }
    public required int[] ColumnIndexes { get; init; }
}
