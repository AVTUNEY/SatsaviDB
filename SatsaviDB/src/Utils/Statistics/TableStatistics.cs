namespace SatsaviDB.Utils.Statistics;

/// <summary>
/// Statistics for a table collected by ANALYZE command
/// </summary>
public class TableStatistics
{
    public string TableName { get; set; }
    public long RowCount { get; set; }
    public long? AnalyzedAt { get; set; }
    public Dictionary<string, ColumnStatistics> ColumnStats { get; set; } = new();

    public TableStatistics(string tableName)
    {
        TableName = tableName;
    }
}

/// <summary>
/// Per-column statistics from ANALYZE
/// </summary>
public class ColumnStatistics
{
    public string ColumnName { get; set; }
    public long? DistinctCount { get; set; }
    public int? AvgWidth { get; set; }
    public object? MinValue { get; set; }
    public object? MaxValue { get; set; }

    public ColumnStatistics(string columnName)
    {
        ColumnName = columnName;
    }
}

/// <summary>
/// Global registry of table statistics indexed by table name
/// </summary>
public sealed class StatisticsRegistry
{
    private readonly Dictionary<string, TableStatistics> _stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public void RecordTableStatistics(TableStatistics stats)
    {
        lock (_lock)
        {
            _stats[stats.TableName] = stats;
            stats.AnalyzedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    public TableStatistics? GetTableStatistics(string tableName)
    {
        lock (_lock)
        {
            return _stats.TryGetValue(tableName, out var stats) ? stats : null;
        }
    }

    public bool HasStatistics(string tableName)
    {
        lock (_lock)
        {
            return _stats.ContainsKey(tableName);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _stats.Clear();
        }
    }

    public IEnumerable<string> GetAnalyzedTables()
    {
        lock (_lock)
        {
            return _stats.Keys.ToList();
        }
    }
}
