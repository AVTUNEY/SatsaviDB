namespace SatsaviDB.Utils.Statistics;

/// <summary>
/// Analyzer that collects statistics from table scans
/// </summary>
public sealed class TableAnalyzer
{
    /// <summary>
    /// Analyze a table and collect row count and column statistics
    /// </summary>
    public static TableStatistics AnalyzeTable(string tableName, Func<object?[]?> rowGetter, int columnCount)
    {
        var stats = new TableStatistics(tableName);
        long rowCount = 0;
        var columnDistinctCounts = new Dictionary<int, HashSet<object>>();
        var columnWidths = new Dictionary<int, List<int>>();

        // Initialize tracking structures
        for (int i = 0; i < columnCount; i++)
        {
            columnDistinctCounts[i] = new();
            columnWidths[i] = new();
        }

        // Scan all rows
        object?[]? row;
        while ((row = rowGetter()) != null)
        {
            rowCount++;
            if (row.Length < columnCount)
                continue;

            for (int i = 0; i < columnCount; i++)
            {
                var val = row[i];

                // Track distinct values (sample first 10K)
                if (columnDistinctCounts[i].Count < 10_000)
                {
                    if (val != null)
                    {
                        columnDistinctCounts[i].Add(val);
                        columnWidths[i].Add(EstimateWidth(val));
                    }
                }
            }
        }

        stats.RowCount = rowCount;

        // Compute per-column statistics
        for (int i = 0; i < columnCount; i++)
        {
            var colStats = new ColumnStatistics($"col{i}");
            colStats.DistinctCount = columnDistinctCounts[i].Count;

            if (columnWidths[i].Count > 0)
            {
                colStats.AvgWidth = (int)columnWidths[i].Average();
            }

            stats.ColumnStats[$"col{i}"] = colStats;
        }

        return stats;
    }

    /// <summary>
    /// Estimate byte width of a value
    /// </summary>
    private static int EstimateWidth(object? value)
    {
        if (value == null)
            return 0;

        return value switch
        {
            int _ => 4,
            long _ => 8,
            float _ => 4,
            double _ => 8,
            bool _ => 1,
            string s => s.Length * 2, // UTF-16
            byte[] ba => ba.Length,
            _ => value.ToString()?.Length ?? 0
        };
    }
}
