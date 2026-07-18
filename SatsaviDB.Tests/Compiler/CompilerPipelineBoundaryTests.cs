using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CompilerPipelineBoundaryTests : IDisposable
{
    private readonly SatsaviConnection _connection = DbHelper.OpenTemporaryFile();

    public CompilerPipelineBoundaryTests()
    {
        DbHelper.Exec(_connection,
            "CREATE TABLE pipeline_items(id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_connection,
            "CREATE INDEX pipeline_category_idx ON pipeline_items(category)");
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void SelectPlanningPipeline_ExposesOrderedPlanningStages()
    {
        var select = Assert.IsType<Select>(new Parser(
            "SELECT name FROM pipeline_items WHERE category = 4 ORDER BY name").ParseOne());

        SelectPlanningResult result = SelectPlanningPipeline.Plan(
            select, _connection.Schema, _connection.CaseSensitiveLike);

        Assert.NotNull(result.BoundSelect);
        Assert.Equal(LogicalPlanKind.Project, result.LogicalPlan.Root.Kind);
        Assert.NotNull(result.PhysicalPlan);
        Assert.False(string.IsNullOrWhiteSpace(result.PhysicalPlan.Detail));
    }

    [Fact]
    public void SelectPlanningPipeline_TraceContainsLogicalAndPhysicalPlans()
    {
        var select = Assert.IsType<Select>(new Parser(
            "SELECT id FROM pipeline_items WHERE category > 2").ParseOne());

        SelectPlanningTraceResult result = SelectPlanningPipeline.PlanWithTrace(
            select, _connection.Schema, _connection.CaseSensitiveLike);
        var rows = LogicalPhysicalPlanBuilder.Explain(result.Planning);

        Assert.NotNull(result.BoundSelect);
        Assert.Contains(rows, row => row.Detail == "LOGICAL PLAN");
        Assert.Contains(rows, row => row.Detail == "PHYSICAL PLAN");
        Assert.Contains(rows, row => row.Detail.StartsWith("RULE ", StringComparison.Ordinal));
    }

    [Fact]
    public void SqlCompilationPipeline_SeparatesParseAndCodeGeneration()
    {
        const string compiledSql = "SELECT id FROM pipeline_items WHERE category = 3";
        const string originalSql = "SELECT id FROM pipeline_items WHERE category = 03";
        var limits = new SatsaviResourceLimits();

        Statement syntax = SqlCompilationPipeline.Parse(
            compiledSql, originalSql, stringPool: null, limits);

        Assert.Equal(originalSql, syntax.OriginalSql);

        using var statement = SqlCompilationPipeline.Generate(
            syntax,
            compiledSql,
            _connection.Schema,
            stringPool: null,
            _connection.CaseSensitiveLike);

        Assert.Equal(compiledSql, statement.Vdbe.ZSql);
        Assert.True(statement.Vdbe.NOp > 0);
    }

    [Fact]
    public void SqlCompilationPipeline_TranslatesParserErrorsAtBoundary()
    {
        var exception = Assert.Throws<SatsaviException>(() =>
            SqlCompilationPipeline.Parse(
                "SELECT (",
                "SELECT (",
                stringPool: null,
                new SatsaviResourceLimits()));

        Assert.StartsWith("Parse error:", exception.Message, StringComparison.Ordinal);
    }
}
