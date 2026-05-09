namespace SatsaviDB.Vdbe;

public sealed class GroupAggFuncSpec
{
    public required string FunctionName { get; init; }
    public required int ArgCount { get; init; }
    public required int ArgOffset { get; init; }
    public required int ResultColumnIndex { get; init; }
    public SatsaviDB.Functions.FuncDef? ResolvedFunction { get; set; }
}

public sealed class GroupAggSpec
{
    public required int StateId { get; init; }
    public required int KeyCount { get; init; }
    public required GroupAggFuncSpec[] Functions { get; init; }
    public required int[] GroupKeyResultColumns { get; init; }
}
