namespace SatsaviDB.Execution;

internal sealed class MovingSumRowsSpec
{
    public required int LeadCursor;
    public required int TrailCursor;
    public required int AmountColumn;
    public required int Preceding;
    public required int Following;
    public required int LimitReg;
    public required int RowidResultIndex;
    public required int SumResultIndex;
    public required int StateReg;
}
