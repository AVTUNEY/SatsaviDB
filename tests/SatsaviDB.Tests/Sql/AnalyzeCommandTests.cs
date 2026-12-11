namespace SatsaviDB.Tests;

using System;
using Xunit;
using SatsaviDB.Infrastructure.Statistics;
using SatsaviDB;

public class AnalyzeCommandTests
{
    [Fact]
    public void GlobalConfig_Provides_Statistics_Registry()
    {

        var stats = GlobalConfig.Instance.Statistics;


        var tableStats = new TableStatistics("test_table");
        tableStats.RowCount = 1000;
        tableStats.ColumnStats["id"] = new ColumnStatistics("id");
        stats.RecordTableStatistics(tableStats);


        Assert.True(stats.HasStatistics("test_table"));
        var retrieved = stats.GetTableStatistics("test_table");
        Assert.NotNull(retrieved);
        Assert.Equal(1000, retrieved.RowCount);
        Assert.True(retrieved.ColumnStats.ContainsKey("id"));


        stats.Clear();
    }

    [Fact]
    public async Task Statistics_Registry_Is_Threadsafe()
    {

        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var tasks = new Task[10];


        for (int i = 0; i < 10; i++)
        {
            int tableIdx = i;
            tasks[i] = Task.Run(() =>
            {
                var tableStat = new TableStatistics($"table_{tableIdx}");
                tableStat.RowCount = 100 + tableIdx;
                stats.RecordTableStatistics(tableStat);
            });
        }
        await Task.WhenAll(tasks);


        for (int i = 0; i < 10; i++)
        {
            var retrieved = stats.GetTableStatistics($"table_{i}");
            Assert.NotNull(retrieved);
            Assert.Equal(100 + i, retrieved.RowCount);
        }


        stats.Clear();
    }

    [Fact]
    public void Statistics_Can_Be_Cleared()
    {

        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var tableStat = new TableStatistics("temp_table");
        tableStat.RowCount = 500;
        stats.RecordTableStatistics(tableStat);
        Assert.True(stats.HasStatistics("temp_table"));


        stats.Clear();


        Assert.False(stats.HasStatistics("temp_table"));
    }

    [Fact]
    public void Column_Statistics_Stores_Distribution_Info()
    {

        var colStats = new ColumnStatistics("age");
        colStats.DistinctCount = 100;
        colStats.AvgWidth = 4;
        colStats.MinValue = 0;
        colStats.MaxValue = 150;


        Assert.Equal(100, colStats.DistinctCount);
        Assert.Equal(4, colStats.AvgWidth);
        Assert.Equal(0, colStats.MinValue);
        Assert.Equal(150, colStats.MaxValue);
    }

    [Fact]
    public void Table_Statistics_Tracks_Analyzed_Time()
    {

        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var beforeTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();


        var tableStat = new TableStatistics("time_test");
        tableStat.RowCount = 100;
        stats.RecordTableStatistics(tableStat);
        var afterTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();


        var retrieved = stats.GetTableStatistics("time_test");
        Assert.NotNull(retrieved);
        Assert.True(retrieved.AnalyzedAt.HasValue);
        Assert.True(retrieved.AnalyzedAt >= beforeTime);
        Assert.True(retrieved.AnalyzedAt <= afterTime);


        stats.Clear();
    }

    [Fact]
    public void Get_Analyzed_Tables_Returns_All_Tables()
    {

        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();


        for (int i = 0; i < 5; i++)
        {
            var table = new TableStatistics($"t{i}");
            table.RowCount = i;
            stats.RecordTableStatistics(table);
        }

        var analyzed = stats.GetAnalyzedTables().ToList();


        Assert.Equal(5, analyzed.Count);
        for (int i = 0; i < 5; i++)
        {
            Assert.Contains($"t{i}", analyzed);
        }


        stats.Clear();
    }
}

