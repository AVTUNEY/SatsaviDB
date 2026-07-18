namespace SatsaviDB.Execution;

public enum GroupAggFastKind : byte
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

public sealed class GroupAggFuncSpec
{
    public required string FunctionName { get; init; }
    public required int ArgCount { get; init; }
    public required int ArgOffset { get; init; }
    public required int ResultColumnIndex { get; init; }
    public SatsaviDB.Functions.FuncDef? ResolvedFunction { get; set; }
    public GroupAggFastKind FastKind { get; set; }
}

public sealed class GroupAggSpec
{
    public required int StateId { get; init; }
    public required int KeyCount { get; init; }
    public required int ArgSlotCount { get; init; }
    public required GroupAggFuncSpec[] Functions { get; init; }
    public required int[] GroupKeyResultColumns { get; init; }
}
