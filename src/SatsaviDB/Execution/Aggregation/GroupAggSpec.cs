namespace SatsaviDB.Execution;

internal enum GroupAggFastKind : byte
{
    Unresolved = 0,
    None = 1,
    CountAll = 2,
    CountNonNull = 3,
    Sum = 4,
    Avg = 5,
    Min = 6,
    Max = 7,
}

internal enum GroupAggFastShape : byte
{
    None = 0,
    CountSumDerivedAvg = 1,
    CountAvgMinMaxSum = 2,
}

internal sealed class GroupAggFuncSpec
{
    public required string FunctionName { get; init; }
    public required int ArgCount { get; init; }
    public required int ArgOffset { get; init; }
    public required int ResultColumnIndex { get; init; }
    public int DerivedFromFunctionIndex { get; set; } = -1;
    public SatsaviDB.Functions.FuncDef? ResolvedFunction { get; set; }
    public GroupAggFastKind FastKind { get; set; }
}

internal sealed class GroupAggSpec
{
    public required int StateId { get; init; }
    public required int KeyCount { get; init; }
    public required int ArgSlotCount { get; init; }
    public required GroupAggFuncSpec[] Functions { get; init; }
    public required int[] GroupKeyResultColumns { get; init; }
    public GroupAggFastShape FastShape { get; init; }
    public int DirectCursor { get; set; } = -1;
    public int DirectKeyColumn { get; set; } = -1;
    public int DirectArgumentColumn { get; set; } = -1;
}
