using System.Collections.Generic;

namespace SatsaviDB.Execution;

internal sealed class CollatedCompoundRows(int[] collationCodes)
{
    private List<(string Key, byte[] Record)> _rows = new();

    internal int[] CollationCodes { get; } = collationCodes;

    internal IReadOnlyList<(string Key, byte[] Record)> Rows => _rows;

    internal void Append(string key, byte[] record) => _rows.Add((key, record));

    internal void UnionDistinct(List<(string Key, byte[] Record)> branch, bool keepFirstPerBranch)
    {
        var positions = new Dictionary<string, int>(System.StringComparer.Ordinal);
        var merged = new List<(string Key, byte[] Record)>(_rows.Count + branch.Count);
        foreach (var row in _rows)
            AddOrReplace(merged, positions, row, replaces: !keepFirstPerBranch);

        HashSet<string>? seenInBranch = keepFirstPerBranch ? new HashSet<string>(System.StringComparer.Ordinal) : null;
        foreach (var row in branch)
            AddOrReplace(merged, positions, row, seenInBranch == null || seenInBranch.Add(row.Key));
        _rows = merged;
    }

    internal void Intersect(HashSet<string> branchKeys) => _rows.RemoveAll(row => !branchKeys.Contains(row.Key));

    internal void Except(HashSet<string> branchKeys) => _rows.RemoveAll(row => branchKeys.Contains(row.Key));

    private static void AddOrReplace(
        List<(string Key, byte[] Record)> rows,
        Dictionary<string, int> positions,
        (string Key, byte[] Record) row,
        bool replaces)
    {
        if (positions.TryAdd(row.Key, rows.Count))
            rows.Add(row);
        else if (replaces)
            rows[positions[row.Key]] = row;
    }
}
