using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal struct AggSlot
{
    public int Key;
    public SatsaviAggContext? Val;
}
