using Xunit;
using SatsaviDB.Diagnostics;
using SatsaviDB.Execution;

namespace SatsaviDB.Tests;

public sealed class SorterAndPatternPerformanceTests
{
    [Fact]
    public void WindowFunctions_OverASpilledSorter_MatchTheInMemoryResult()
    {
        const string sql =
            "SELECT id, sum(v) OVER w, group_concat(k) OVER (w ROWS 1 PRECEDING), count(*) OVER (w GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE GROUP), " +
            "rank() OVER w, lag(k, 2) OVER w, nth_value(id, 3) OVER (w RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING EXCLUDE TIES) " +
            "FROM n WINDOW w AS (PARTITION BY p ORDER BY k DESC NULLS FIRST) ORDER BY id";
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE n(id INTEGER PRIMARY KEY, p TEXT, k TEXT, v)");
        for (int id = 1; id <= 120; id++)
            DbHelper.Exec(connection, $"INSERT INTO n VALUES ({id}, 'partition-{id % 4}', {(id % 11 == 0 ? "NULL" : $"'key-{id * 7 % 13}'")}, {id}.25)");
        try
        {
            List<string[]> inMemory = DbHelper.Query(connection, sql);
            BenchmarkDiagnostics.Reset();
            BenchmarkDiagnostics.Enabled = true;
            GlobalConfig.Instance.ExternalSortThreshold = 2 * 1024;
            List<string[]> spilled = DbHelper.Query(connection, sql);

            Assert.True(BenchmarkDiagnostics.Snapshot().SorterRuns > 1);
            Assert.Equal(120, spilled.Count);
            Assert.Equal(inMemory, spilled);
        }
        finally
        {
            BenchmarkDiagnostics.Enabled = false;
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }
    }

    [Fact]
    public void SorterState_CreatesMultipleBoundedRunsAndSupportsRandomReads()
    {
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        var sorter = new SorterState { NOrderBy = 1, Desc = [false] };
        var row = new Mem[2];
        try
        {
            BenchmarkDiagnostics.Reset();
            BenchmarkDiagnostics.Enabled = true;
            GlobalConfig.Instance.ExternalSortThreshold = 2 * 1024;
            for (int i = 199; i >= 0; i--)
            {
                row[0].SetInt64(i);
                row[1].SetInt64(i * 10L);
                sorter.AddRow(row, 0, 2);
            }

            sorter.CompleteSort();

            Assert.True(sorter.SpillRunCount > 1);
            Assert.Equal(200, sorter.RowCount);
            Assert.Equal(0, sorter.Row(0)[0].I);
            Assert.Equal(1_230, sorter.Row(123)[1].I);
            Assert.Equal(1_990, sorter.Row(199)[1].I);
            BenchmarkDiagnosticsSnapshot diagnostics = BenchmarkDiagnostics.Snapshot();
            Assert.True(diagnostics.SorterRuns > 1);
            Assert.True(diagnostics.SorterSpillBytes > 0);
            Assert.True(diagnostics.TemporaryFileBytesWritten >= diagnostics.SorterSpillBytes);
            Assert.True(diagnostics.TemporaryFileBytesRead > 0);
        }
        finally
        {
            BenchmarkDiagnostics.Enabled = false;
            row[0].Release();
            row[1].Release();
            sorter.ReleaseBuffers();
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }
    }

    [Fact]
    public void SorterState_SequentialSpillMergeAvoidsMergedFileRoundTrip()
    {
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        var sorter = new SorterState
        {
            NOrderBy = 1,
            Desc = [false],
            MaterializeMergedOutput = false,
        };
        var row = new Mem[2];
        try
        {
            BenchmarkDiagnostics.Reset();
            BenchmarkDiagnostics.Enabled = true;
            GlobalConfig.Instance.ExternalSortThreshold = 2 * 1024;
            for (int i = 199; i >= 0; i--)
            {
                row[0].SetInt64(i);
                row[1].SetInt64(i * 10L);
                sorter.AddRow(row, 0, 2);
            }

            sorter.CompleteSort();

            Assert.True(sorter.SpillRunCount > 1);
            foreach (int i in new[] { 0, 123, 199 })
            {
                Assert.Equal(i, sorter.Row(i)[0].I);
                Assert.Equal(i * 10L, sorter.Row(i)[1].I);
            }
            BenchmarkDiagnosticsSnapshot diagnostics = BenchmarkDiagnostics.Snapshot();
            Assert.Equal(diagnostics.SorterSpillBytes, diagnostics.TemporaryFileBytesWritten);
            Assert.Equal(diagnostics.SorterSpillBytes, diagnostics.TemporaryFileBytesRead);
        }
        finally
        {
            BenchmarkDiagnostics.Enabled = false;
            row[0].Release();
            row[1].Release();
            sorter.ReleaseBuffers();
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }
    }

    [Fact]
    public void UnboundedSort_SpillsAndPreservesOrderingAndNulls()
    {
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        string[] filesBefore = Directory.GetFiles(Path.GetTempPath(), "satsavidb-sort-*.tmp");
        try
        {
            GlobalConfig.Instance.ExternalSortThreshold = 4 * 1024;
            using var connection = new SatsaviConnection(":memory:");
            connection.Open();
            connection.ExecuteNonQuery("CREATE TABLE spill_sort(id INTEGER PRIMARY KEY, key_value TEXT)");
            connection.ExecuteNonQuery("BEGIN");
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO spill_sort VALUES (?1, ?2)";
                insert.Prepare();
                for (int i = 0; i < 500; i++)
                {
                    insert.Parameters.Clear();
                    insert.Parameters.AddWithValue("?1", i);
                    insert.Parameters.AddWithValue("?2", i % 37 == 0 ? null : $"key-{(500 - i) % 41:D2}");
                    insert.ExecuteNonQuery();
                }
            }
            connection.ExecuteNonQuery("COMMIT");

            var rows = DbHelper.Query(connection,
                "SELECT id, key_value FROM spill_sort ORDER BY key_value DESC, id ASC");

            Assert.Equal(500, rows.Count);
            var expected = rows
                .OrderByDescending(static row => row[1] == "null" ? null : row[1], StringComparer.Ordinal)
                .ThenBy(static row => long.Parse(row[0]))
                .ToArray();
            Assert.Equal(expected, rows);

            var offsetIds = DbHelper.Column(connection,
                "SELECT id FROM spill_sort ORDER BY key_value DESC, id ASC LIMIT 1000000 OFFSET 123");
            Assert.Equal(expected.Skip(123).Select(static row => row[0]), offsetIds);
        }
        finally
        {
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }

        Assert.Equal(filesBefore.Order(),
            Directory.GetFiles(Path.GetTempPath(), "satsavidb-sort-*.tmp").Order());
    }

    [Fact]
    public void UnboundedSort_EarlyReaderDisposeDeletesStreamingRuns()
    {
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        string[] filesBefore = Directory.GetFiles(Path.GetTempPath(), "satsavidb-sort-*.tmp");
        try
        {
            GlobalConfig.Instance.ExternalSortThreshold = 4 * 1024;
            using var connection = new SatsaviConnection(":memory:");
            connection.Open();
            connection.ExecuteNonQuery("CREATE TABLE spill_cleanup(id INTEGER PRIMARY KEY, value TEXT)");
            connection.ExecuteNonQuery("BEGIN");
            for (int i = 0; i < 500; i++)
                connection.ExecuteNonQuery($"INSERT INTO spill_cleanup VALUES ({i}, 'value-{500 - i:D4}')");
            connection.ExecuteNonQuery("COMMIT");

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id, value FROM spill_cleanup ORDER BY value, id";
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
            }
        }
        finally
        {
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }

        Assert.Equal(filesBefore.Order(),
            Directory.GetFiles(Path.GetTempPath(), "satsavidb-sort-*.tmp").Order());
    }

    [Fact]
    public void WindowRandomAccess_WorksAfterSorterSpill()
    {
        long originalThreshold = GlobalConfig.Instance.ExternalSortThreshold;
        try
        {
            GlobalConfig.Instance.ExternalSortThreshold = 4 * 1024;
            using var connection = new SatsaviConnection(":memory:");
            connection.Open();
            connection.ExecuteNonQuery("CREATE TABLE spill_window(id INTEGER PRIMARY KEY, value INTEGER)");
            connection.ExecuteNonQuery("BEGIN");
            for (int i = 1; i <= 300; i++)
                connection.ExecuteNonQuery($"INSERT INTO spill_window VALUES ({i}, {i * 10})");
            connection.ExecuteNonQuery("COMMIT");

            var values = DbHelper.Column(connection,
                "SELECT LAG(value, 7, -1) OVER (ORDER BY id) FROM spill_window ORDER BY id");

            Assert.Equal(300, values.Count);
            Assert.All(values.Take(7), static value => Assert.Equal("-1", value));
            Assert.Equal("10", values[7]);
            Assert.Equal("2930", values[^1]);
        }
        finally
        {
            GlobalConfig.Instance.ExternalSortThreshold = originalThreshold;
        }
    }

    [Theory]
    [InlineData("a%z", "abbbbbz", true)]
    [InlineData("a_b", "a😀b", false)]
    [InlineData("a__b", "a😀b", true)]
    [InlineData("%Ä%", "xxäyy", true)]
    [InlineData("x\\%y", "x%y", true)]
    public void LikeMatcher_PreservesUtf16AndEscapeSemantics(string pattern, string text, bool expected)
    {
        Assert.Equal(expected,
            SatsaviDB.Functions.BuiltinFunctions.LikeMatch(pattern, text, '\\'));
    }

    [Fact]
    public void LikeSql_HandlesNonAsciiEscapeWithoutStringFallback()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();

        Assert.Equal(1L, connection.ExecuteScalar("SELECT 'x%y' LIKE 'xÄ%y' ESCAPE 'Ä'"));
    }

    [Fact]
    public void LikeSql_EnforcesConfiguredPatternComplexityLimit()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 'value' LIKE ?1";
        command.Parameters.AddWithValue("?1", new string('a', SatsaviLimits.MaxLikePatternLength + 1));

        var error = Assert.Throws<SatsaviException>(() => command.ExecuteScalar());
        Assert.Contains("pattern too complex", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdversarialWildcardPatterns_CompleteWithoutRecursiveBacktracking()
    {
        string likePattern = string.Concat(Enumerable.Repeat("%a", 2_000)) + "%z";
        string globPattern = string.Concat(Enumerable.Repeat("*a", 2_000)) + "*z";
        string text = new string('a', 4_000) + "y";

        var task = Task.Run(() =>
        {
            Assert.False(SatsaviDB.Functions.BuiltinFunctions.LikeMatch(likePattern, text, null));
            Assert.False(SatsaviDB.Functions.BuiltinFunctions.GlobMatch(globPattern, text));
        });

        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.True(completed == task, "Wildcard matching exceeded its bounded execution time.");
        await task;
    }
}
