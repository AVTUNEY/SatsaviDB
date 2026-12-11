namespace SatsaviDB.Infrastructure.Statistics;


internal class TableStatistics
{
    public string TableName { get; set; }
    public long RowCount { get; set; }

    public TableStatistics(string tableName)
    {
        TableName = tableName;
    }
}
