namespace SatsaviDB.Execution;

internal static class VacuumOperation
{
    internal const int CheckOnly = 0;
    internal const int Compact = 1;
    internal const int CopyToFile = 2;
}
