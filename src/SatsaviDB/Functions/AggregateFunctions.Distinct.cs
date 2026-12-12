using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static partial class AggregateFunctions
{
    internal const string DistinctWrapperPrefix = "__distinct_";

    private static readonly string[] s_distinctWrappedAggregates =
        ["group_concat", "json_group_array", "median", "first", "last"];

    private static void RegisterDistinctWrappers()
    {
        foreach (string name in s_distinctWrappedAggregates)
        {
            FuncDef inner = FunctionRegistry.LookupAggregate(name)!;
            RegisterDistinctWrapper(name, inner, null, string.Empty);
            RegisterDistinctWrapper(name, inner, "NOCASE", "__nocase");
            RegisterDistinctWrapper(name, inner, "RTRIM", "__rtrim");
        }
    }

    private static void RegisterDistinctWrapper(string name, FuncDef inner, string? collation, string suffix)
    {
        SatsaviAggStepFunc innerStep = inner.Step!;
        SatsaviAggFinalFunc innerFinal = inner.Final!;
        A(DistinctWrapperPrefix + name + suffix, 1,
            (agg, args) => DistinctWrapperStep(agg, args, innerStep, collation),
            (agg, ctx) => innerFinal((agg.UserData as DistinctAggregateState)?.Inner ?? new SatsaviAggContext(), ctx));
    }

    private static void DistinctWrapperStep(
        SatsaviAggContext agg, Mem[] args, SatsaviAggStepFunc innerStep, string? collation)
    {
        if (agg.ArgCount == 0)
            return;
        var state = agg.UserData as DistinctAggregateState;
        if (state == null)
        {
            state = new DistinctAggregateState(collation);
            agg.UserData = state;
        }
        if (!state.Seen.TryAdd(in args[0]))
            return;
        state.Inner.ArgCount = agg.ArgCount;
        innerStep(state.Inner, args);
    }

    private sealed class DistinctAggregateState : IDisposable
    {
        public DistinctAggregateState(string? collation) => Seen = new DistinctValueSet(collation);

        public DistinctValueSet Seen { get; }

        public SatsaviAggContext Inner { get; } = new();

        public void Dispose()
        {
            Seen.Dispose();
            Inner.Reset();
        }
    }
}
