using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static void ExecuteVirtualTableMarker(in VdbeOp op)
    {
    }

    private void ExecuteRTreeFilter(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor?.RTreeTable == null)
            return;

        int dimensions = op.P2;
        int firstRegister = op.P3;
        var minimums = new double[dimensions];
        var maximums = new double[dimensions];
        for (int dimension = 0; dimension < dimensions; dimension++)
        {
            ref readonly var minimum = ref registers[firstRegister + dimension * 2];
            ref readonly var maximum = ref registers[firstRegister + dimension * 2 + 1];
            minimums[dimension] = (minimum.Flags & MemFlags.Real) != 0
                ? minimum.R
                : IntVal(minimum);
            maximums[dimension] = (maximum.Flags & MemFlags.Real) != 0
                ? maximum.R
                : IntVal(maximum);
        }

        cursor.RTreeScanEnum?.Dispose();
        cursor.RTreeScanEnum = null;
        var matches = cursor.RTreeMatchRowids ??= PooledRowidListPool.Rent();
        matches.Clear();
        bool ascending = true;
        long previousRowid = long.MinValue;
        foreach (var entry in cursor.RTreeTable.Entries)
        {
            double[] coordinates = entry.Value;
            bool match = true;
            for (int i = 0; i + 1 < coordinates.Length; i += 2)
            {
                int dimension = i / 2;
                if (dimension < maximums.Length && maximums[dimension] < coordinates[i] ||
                    dimension < minimums.Length && minimums[dimension] > coordinates[i + 1])
                {
                    match = false;
                    break;
                }
            }
            if (!match)
                continue;
            ascending &= entry.Key >= previousRowid;
            previousRowid = entry.Key;
            matches.Add(entry.Key);
        }
        if (!ascending)
            matches.SortUnread();
        cursor.RTreeMatchIdx = 0;
    }

    private void ExecuteFtsScan(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        var tableName = op.P4.Z;
        if (cursor?.FtsTable == null || tableName == null ||
            _v.Db is not SatsaviConnection connection)
        {
            return;
        }

        ref readonly var queryMem = ref registers[op.P2];
        if ((queryMem.Flags & MemFlags.Str) == 0 || queryMem.Z == null)
        {
            cursor.FtsMatchRows = SatsaviDB.Compiler.FtsMatches.None;
            return;
        }

        var queryUtf8 = queryMem.Z.AsSpan(0, queryMem.N);
        if (!connection.TryGetCachedFtsMatch(tableName, queryUtf8, out var matches))
        {
            string query = System.Text.Encoding.UTF8.GetString(queryUtf8);
            matches = cursor.FtsTable.Match(query);
            connection.CacheFtsMatch(tableName, query, matches);
        }

        cursor.FtsScanEnum?.Dispose();
        cursor.FtsScanEnum = null;
        cursor.FtsMatchRows = matches;
        connection.LastFtsRowid = null;
    }
}
