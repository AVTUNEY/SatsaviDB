using SatsaviDB.Functions;

namespace SatsaviDB.Vdbe;

public struct AggSlot 
{ 
    public int Key; 
    public SatsaviAggContext? Val; 
}
