using System.Collections.Generic;
using System.Text;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private const int CompoundDistinctFirstMode = 1;
    private const int CompoundIntersectMode = 5;
    private const int CompoundExceptMode = 6;
    private const int CompoundUnionMode = 7;

    private void ExecuteCollatedCompoundBranch(
        VdbeCursor cursor, CollatedCompoundRows rows, int mode, bool keepFirstPerBranch, SatsaviStatement branch)
    {
        switch (mode)
        {
            case CompoundIntersectMode:
                rows.Intersect(ReadCollatedKeys(branch, rows.CollationCodes));
                break;
            case CompoundExceptMode:
                rows.Except(ReadCollatedKeys(branch, rows.CollationCodes));
                break;
            case CompoundDistinctFirstMode:
            case CompoundUnionMode:
                rows.UnionDistinct(ReadCollatedRows(branch, rows.CollationCodes), keepFirstPerBranch);
                break;
            default:
                foreach (var (key, record) in ReadCollatedRows(branch, rows.CollationCodes))
                    rows.Append(key, record);
                break;
        }

        var output = cursor.EphRows!;
        if (output is EphemeralRowList tracked)
            tracked.ClearNoReturn();
        else
            output.Clear();
        foreach (var (_, record) in rows.Rows)
            AddOwnedSerializedEphRow(output, record, pooled: false);
    }

    private HashSet<string> ReadCollatedKeys(SatsaviStatement branch, int[] collationCodes)
    {
        var keys = new HashSet<string>(System.StringComparer.Ordinal);
        while (StepSubquery(branch))
        {
            if (branch.Vdbe.PResultRow is { } row)
                keys.Add(CollatedRowKey(row.AsSpan(0, branch.Vdbe.NResColumn), collationCodes));
        }

        return keys;
    }

    private List<(string Key, byte[] Record)> ReadCollatedRows(SatsaviStatement branch, int[] collationCodes)
    {
        var rows = new List<(string Key, byte[] Record)>();
        while (StepSubquery(branch))
        {
            if (branch.Vdbe.PResultRow is not { } row)
                continue;
            var values = row.AsSpan(0, branch.Vdbe.NResColumn);
            var (record, pooled) = SerializeMemRowOwned(values);
            byte[] owned = pooled ? (byte[])record.Clone() : record;
            DiscardSerializedRow(record, pooled);
            rows.Add((CollatedRowKey(values, collationCodes), owned));
        }

        return rows;
    }

    private string CollatedRowKey(ReadOnlySpan<Mem> row, int[] collationCodes)
    {
        var key = new StringBuilder();
        for (int i = 0; i < row.Length; i++)
        {
            string part = CollatedSetKey(in row[i], i < collationCodes.Length ? collationCodes[i] : 0);
            key.Append(part.Length).Append(':').Append(part);
        }

        return key.ToString();
    }
}
