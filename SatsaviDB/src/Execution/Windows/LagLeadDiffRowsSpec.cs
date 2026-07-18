namespace SatsaviDB.Execution;

internal sealed class LagLeadDiffRowsSpec
{
    public required int AmountColumn;
    public required int LimitReg;
    public required int RowidResultIndex;
    public required int LagDiffResultIndex;
    public required int LeadDiffResultIndex;
    public required int StateReg;
    public required int ResultColumnCount;
}
