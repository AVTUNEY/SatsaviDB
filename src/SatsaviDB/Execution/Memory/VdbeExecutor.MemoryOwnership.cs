using System.Runtime.CompilerServices;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static readonly HashJoinTablePool s_hashTablePool = new(50);

    private Utf8ConversionCache Utf8Cache =>
        _frame.Utf8Cache ??= new Utf8ConversionCache(capacity: 128);

    private static HashJoinTablePool HashTablePool => s_hashTablePool;

    private ExecutionMemoryBudget? ExecutionMemory
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_v.Db as SatsaviConnection)?.ExecutionMemory;
    }
}
