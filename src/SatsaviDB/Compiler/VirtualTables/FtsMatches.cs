namespace SatsaviDB.Compiler;

internal sealed class FtsMatches
{
    internal static FtsMatches None { get; } = new([]);

    internal FtsMatches(long[] ascendingRowids)
    {
        Rowids = ascendingRowids;
    }

    internal long[] Rowids { get; }

    internal int Count => Rowids.Length;

    internal bool Contains(long rowid) => Array.BinarySearch(Rowids, rowid) >= 0;
}
