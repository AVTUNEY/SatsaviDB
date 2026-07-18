namespace SatsaviDB.Compiler;

/// <summary>
/// Defines the ordered binding, logical-optimization, and physical-planning
/// boundary for SELECT statements. Code generation consumes the result but is
/// intentionally not owned by this pipeline.
/// </summary>
internal static class SelectPlanningPipeline
{
    internal static SelectPlanningResult Plan(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike = false)
    {
        BoundSelect boundSelect = new Binder(schema).BindSelect(select);
        LogicalPlan logicalPlan = new LogicalOptimizer().Optimize(boundSelect);
        PhysicalPlanNode physicalPlan = LogicalPhysicalPlanBuilder.Build(
            logicalPlan, schema, caseSensitiveLike);
        return new SelectPlanningResult(boundSelect, logicalPlan, physicalPlan);
    }

    internal static SelectPlanningTraceResult PlanWithTrace(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike = false)
    {
        BoundSelect boundSelect = new Binder(schema).BindSelect(select);
        LogicalOptimizationResult optimization =
            new LogicalOptimizer().OptimizeWithTrace(boundSelect);
        PhysicalPlanNode physicalPlan = LogicalPhysicalPlanBuilder.Build(
            optimization.OptimizedPlan, schema, caseSensitiveLike);
        var planning = new LogicalPhysicalPlanningResult(optimization, physicalPlan);
        return new SelectPlanningTraceResult(boundSelect, planning);
    }
}

internal readonly struct SelectPlanningResult
{
    internal SelectPlanningResult(
        BoundSelect boundSelect,
        LogicalPlan logicalPlan,
        PhysicalPlanNode physicalPlan)
    {
        BoundSelect = boundSelect;
        LogicalPlan = logicalPlan;
        PhysicalPlan = physicalPlan;
    }

    internal BoundSelect BoundSelect { get; }
    internal LogicalPlan LogicalPlan { get; }
    internal PhysicalPlanNode PhysicalPlan { get; }
}

internal readonly struct SelectPlanningTraceResult
{
    internal SelectPlanningTraceResult(
        BoundSelect boundSelect,
        LogicalPhysicalPlanningResult planning)
    {
        BoundSelect = boundSelect;
        Planning = planning;
    }

    internal BoundSelect BoundSelect { get; }
    internal LogicalPhysicalPlanningResult Planning { get; }
}
