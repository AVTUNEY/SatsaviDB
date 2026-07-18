using System;
using System.Collections.Generic;
using System.Text;

namespace SatsaviDB.Compiler;

internal sealed class LogicalOptimizer
{
    public LogicalPlan Optimize(BoundSelect select)
        => Optimize(LogicalPlanBuilder.Build(select));

    public LogicalPlan Optimize(LogicalPlan plan)
        => OptimizeWithTrace(plan).OptimizedPlan;

    public LogicalOptimizationResult OptimizeWithTrace(BoundSelect select)
        => OptimizeWithTrace(LogicalPlanBuilder.Build(select));

    public LogicalOptimizationResult OptimizeWithTrace(LogicalPlan plan)
    {
        LogicalPlanValidator.Validate(plan);

        var steps = new List<LogicalOptimizationStep>();
        var current = plan;

        current = ApplyRule(
            current,
            steps,
            "predicate pushdown",
            LogicalPredicatePushdown.PushDown);

        current = ApplyRule(
            current,
            steps,
            "projection pruning",
            LogicalProjectionPruner.Prune);

        LogicalPlanValidator.Validate(current);
        return new LogicalOptimizationResult(plan, current, steps);
    }

    private static LogicalPlan ApplyRule(
        LogicalPlan input,
        List<LogicalOptimizationStep> steps,
        string ruleName,
        Func<LogicalPlan, LogicalPlan> rule)
    {
        LogicalPlanValidator.Validate(input);
        var before = Fingerprint(input);
        var output = rule(input);
        LogicalPlanValidator.Validate(output);
        var after = Fingerprint(output);
        steps.Add(new LogicalOptimizationStep(ruleName, before, after, !string.Equals(before, after, StringComparison.Ordinal)));
        return output;
    }

    private static string Fingerprint(LogicalPlan plan)
    {
        var sb = new StringBuilder();
        AppendNodeFingerprint(plan.Root, sb);
        return sb.ToString();
    }

    private static void AppendNodeFingerprint(LogicalPlanNode node, StringBuilder sb)
    {
        sb.Append(node.Kind);
        sb.Append('(');
        for (int i = 0; i < node.OutputColumns.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            var column = node.OutputColumns[i];
            sb.Append(column.Table.SourceIndex);
            sb.Append(':');
            sb.Append(column.Table.BindingName);
            sb.Append('.');
            sb.Append(column.ColumnIndex);
        }
        sb.Append(')');

        if (node.Predicate != null)
        {
            sb.Append("[pred:");
            sb.Append(node.Predicate.Name);
            sb.Append(']');
        }

        if (node.Projections.Count > 0)
        {
            sb.Append("[proj:");
            sb.Append(node.Projections.Count);
            sb.Append(']');
        }

        foreach (var child in node.Children)
        {
            sb.Append("->");
            AppendNodeFingerprint(child, sb);
        }
    }
}

internal sealed class LogicalOptimizationResult
{
    public LogicalPlan InitialPlan { get; }
    public LogicalPlan OptimizedPlan { get; }
    public IReadOnlyList<LogicalOptimizationStep> Steps { get; }

    public LogicalOptimizationResult(
        LogicalPlan initialPlan,
        LogicalPlan optimizedPlan,
        IReadOnlyList<LogicalOptimizationStep> steps)
    {
        InitialPlan = initialPlan;
        OptimizedPlan = optimizedPlan;
        Steps = steps;
    }
}

internal sealed class LogicalOptimizationStep
{
    public string RuleName { get; }
    public string BeforeFingerprint { get; }
    public string AfterFingerprint { get; }
    public bool Changed { get; }

    public LogicalOptimizationStep(string ruleName, string beforeFingerprint, string afterFingerprint, bool changed)
    {
        RuleName = ruleName;
        BeforeFingerprint = beforeFingerprint;
        AfterFingerprint = afterFingerprint;
        Changed = changed;
    }
}
