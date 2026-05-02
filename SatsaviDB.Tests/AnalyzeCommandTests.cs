namespace SatsaviDB.Tests;

using System;
using Xunit;
using SatsaviDB.Utils.Statistics;
using SatsaviDB;

public class AnalyzeCommandTests
{
    [Fact]
    public void GlobalConfig_Provides_Statistics_Registry()
    {
        // Arrange
        var stats = GlobalConfig.Instance.Statistics;
        
        // Act
        var tableStats = new TableStatistics("test_table");
        tableStats.RowCount = 1000;
        tableStats.ColumnStats["id"] = new ColumnStatistics("id");
        stats.RecordTableStatistics(tableStats);

        // Assert
        Assert.True(stats.HasStatistics("test_table"));
        var retrieved = stats.GetTableStatistics("test_table");
        Assert.NotNull(retrieved);
        Assert.Equal(1000, retrieved.RowCount);
        Assert.True(retrieved.ColumnStats.ContainsKey("id"));
        
        // Cleanup
        stats.Clear();
    }

    [Fact]
    public void Statistics_Registry_Is_Threadsafe()
    {
        // Arrange
        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var tasks = new Task[10];

        // Act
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
        Task.WaitAll(tasks);

        // Assert
        for (int i = 0; i < 10; i++)
        {
            var retrieved = stats.GetTableStatistics($"table_{i}");
            Assert.NotNull(retrieved);
            Assert.Equal(100 + i, retrieved.RowCount);
        }
        
        // Cleanup
        stats.Clear();
    }

    [Fact]
    public void Statistics_Can_Be_Cleared()
    {
        // Arrange
        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var tableStat = new TableStatistics("temp_table");
        tableStat.RowCount = 500;
        stats.RecordTableStatistics(tableStat);
        Assert.True(stats.HasStatistics("temp_table"));

        // Act
        stats.Clear();

        // Assert
        Assert.False(stats.HasStatistics("temp_table"));
    }

    [Fact]
    public void Column_Statistics_Stores_Distribution_Info()
    {
        // Arrange
        var colStats = new ColumnStatistics("age");
        colStats.DistinctCount = 100;
        colStats.AvgWidth = 4;
        colStats.MinValue = 0;
        colStats.MaxValue = 150;

        // Act & Assert
        Assert.Equal(100, colStats.DistinctCount);
        Assert.Equal(4, colStats.AvgWidth);
        Assert.Equal(0, colStats.MinValue);
        Assert.Equal(150, colStats.MaxValue);
    }

    [Fact]
    public void Table_Statistics_Tracks_Analyzed_Time()
    {
        // Arrange
        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        var beforeTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        
        // Act
        var tableStat = new TableStatistics("time_test");
        tableStat.RowCount = 100;
        stats.RecordTableStatistics(tableStat);
        var afterTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Assert
        var retrieved = stats.GetTableStatistics("time_test");
        Assert.NotNull(retrieved);
        Assert.True(retrieved.AnalyzedAt.HasValue);
        Assert.True(retrieved.AnalyzedAt >= beforeTime);
        Assert.True(retrieved.AnalyzedAt <= afterTime);
        
        // Cleanup
        stats.Clear();
    }

    [Fact]
    public void Get_Analyzed_Tables_Returns_All_Tables()
    {
        // Arrange
        var stats = GlobalConfig.Instance.Statistics;
        stats.Clear();
        
        // Act
        for (int i = 0; i < 5; i++)
        {
            var table = new TableStatistics($"t{i}");
            table.RowCount = i;
            stats.RecordTableStatistics(table);
        }
        
        var analyzed = stats.GetAnalyzedTables().ToList();

        // Assert
        Assert.Equal(5, analyzed.Count);
        for (int i = 0; i < 5; i++)
        {
            Assert.Contains($"t{i}", analyzed);
        }
        
        // Cleanup
        stats.Clear();
    }
}

