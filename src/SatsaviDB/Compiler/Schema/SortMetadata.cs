namespace SatsaviDB.Compiler;

internal class SortMetadata
{
    public int SorterCursor { get; set; }

    public bool UseExternalSort { get; set; }

    public int? Limit { get; set; }

    public int SortColumnCount { get; set; }

    public bool SortDescending { get; set; }

    public override string ToString()
        => $"SorterCursor={SorterCursor}, ExternalSort={UseExternalSort}, Limit={Limit}, Cols={SortColumnCount}";
}
