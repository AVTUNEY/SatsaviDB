using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedAnalyzeDifferentialTests : IDisposable
{
    private readonly AttachedDatabaseFeatureScript _script = new();

    public void Dispose() => _script.Dispose();

    private void AssertSame(string main, params string[] statements)
        => _script.AssertSame(main, statements);

    private const string MainStat = "SELECT count(*) FROM main.{master} WHERE name = '{stat1}'";
    private const string AuxStat = "SELECT count(*) FROM aux.{master} WHERE name = '{stat1}'";
    private const string TempStat = "SELECT count(*) FROM {temp_master} WHERE name = '{stat1}'";

    [Fact]
    public void AnalyzeSchema_WritesStatisticsIntoThatDatabaseOnly()
    {
        AssertSame("main",
            "CREATE TABLE m(a)",
            "CREATE INDEX mi ON m(a)",
            "INSERT INTO m VALUES(1), (2)",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE TABLE aux.t(a, b)",
            "CREATE INDEX aux.ti ON t(a)",
            "INSERT INTO aux.t VALUES(1, 1), (1, 2), (2, 3)",
            "ANALYZE aux",
            AuxStat,
            MainStat,
            "SELECT a, b FROM aux.t WHERE a = 1 ORDER BY b",
            "ANALYZE aux.t",
            "ANALYZE aux.ti",
            "ANALYZE ti",
            "ANALYZE t",
            AuxStat,
            MainStat,
            "ANALYZE aux.nosuch",
            "ANALYZE nosuch",
            "ANALYZE nosuchdb.t",
            "ANALYZE aux.m",
            "ANALYZE main.t",
            MainStat,
            "ANALYZE m",
            MainStat,
            "DETACH DATABASE aux",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            AuxStat,
            "SELECT a, b FROM aux.t WHERE a = 1 ORDER BY b");

        AssertSame("aux",
            "SELECT group_concat(name, ',') FROM (SELECT name FROM {master} ORDER BY name)",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void AnalyzeWithoutTarget_CoversMainAndAttachedButNotTemp()
    {
        AssertSame("main",
            "CREATE TABLE m(a)",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "ATTACH DATABASE ':memory:' AS mem",
            "CREATE TABLE aux.t(a)",
            "CREATE TABLE mem.x(a)",
            "CREATE TEMP TABLE tt(a)",
            "ANALYZE",
            MainStat,
            AuxStat,
            "SELECT count(*) FROM mem.{master} WHERE name = '{stat1}'",
            TempStat,
            "ANALYZE temp",
            TempStat,
            "ANALYZE tt",
            "SELECT count(*) FROM tt");
    }

    [Fact]
    public void AnalyzeAttached_RollsBackWithTheTransaction()
    {
        AssertSame("main",
            "ATTACH DATABASE '{dir}aux.db' AS aux",
            "CREATE TABLE aux.t(a)",
            "CREATE INDEX aux.ti ON t(a)",
            "INSERT INTO aux.t VALUES(1), (2)",
            "BEGIN",
            "ANALYZE aux",
            AuxStat,
            "ROLLBACK",
            AuxStat,
            MainStat,
            "BEGIN",
            "ANALYZE aux.t",
            "INSERT INTO aux.t VALUES(3)",
            "COMMIT",
            AuxStat,
            "SELECT count(*) FROM aux.t");
    }

    [Fact]
    public void AnalyzeTemp_CreatesStatisticsInTempEvenWithoutTempTables()
    {
        AssertSame("main",
            "CREATE TABLE m(a)",
            "ANALYZE temp",
            TempStat,
            MainStat);
    }

    [Fact]
    public void AttachedStatistics_ArePersistedAndLoadedForThatSchema()
    {
        string mainPath = _script.PathFor("t", "main");
        string auxPath = _script.PathFor("t", "aux");
        using (var connection = DbHelper.OpenFile(mainPath))
        {
            DbHelper.Exec(connection, $"ATTACH DATABASE '{auxPath}' AS aux");
            DbHelper.Exec(connection, "CREATE TABLE aux.t(a, b)");
            DbHelper.Exec(connection, "CREATE INDEX aux.ti ON t(a)");
            DbHelper.Exec(connection, "INSERT INTO aux.t VALUES(1, 1), (1, 2), (2, 3)");
            DbHelper.Exec(connection, "ANALYZE aux");
            Assert.Equal(
                "index:ti=3:2,table:t=3:",
                DbHelper.Scalar(connection,
                    "SELECT group_concat(stat_key || '=' || row_count || ':' || ifnull(distinct_counts, ''), ',') " +
                    "FROM (SELECT * FROM aux.satsavi_stat1 ORDER BY stat_key)"));
        }

        using (var reopened = DbHelper.OpenFile(mainPath))
        {
            DbHelper.Exec(reopened, $"ATTACH DATABASE '{auxPath}' AS aux");
            TableInfo table = reopened.Schema.FindTableInSchema("t", "aux")!;
            Assert.Equal(3, table.Statistics?.RowCount);
            IndexInfo index = reopened.Schema.FindIndex("ti", "aux")!;
            Assert.Equal(3, index.Statistics?.RowCount);
            Assert.Equal(new long[] { 2 }, index.Statistics?.DistinctPrefixCounts);
        }
    }
}
