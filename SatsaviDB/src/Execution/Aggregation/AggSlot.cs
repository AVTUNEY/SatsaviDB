using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

public struct AggSlot
{
    public int Key;
    public SatsaviAggContext? Val;
}
