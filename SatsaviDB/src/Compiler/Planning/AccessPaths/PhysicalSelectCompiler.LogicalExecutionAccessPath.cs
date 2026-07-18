using System;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static QueryPlan? TryBuildLogicalExecutionAccessPath(Select sel, DatabaseSchema schema, bool caseSensitiveLike)
    {
        if (sel.From.Count != 1 ||
            sel.From[0].TableName == null ||
            sel.From[0].SubSelect != null ||
            sel.From[0].ValuesList != null ||
            sel.From[0].FuncName != null ||
            sel.Where == null)
        {
            return null;
        }

        try
        {
            SelectPlanningResult planning =
                SelectPlanningPipeline.Plan(sel, schema);
            var physical = planning.PhysicalPlan;
            var accessPath = FindSingleTableAccessPath(physical);
            if (accessPath == null)
                return null;

            if (accessPath.UsedTerms.Count == 0)
                return null;

            var residualWhere = RemovePlannedAccessTerms(sel.Where, accessPath);
            if (residualWhere != null && accessPath.RemainingTerms.Count == 0)
                return null;
            if (residualWhere != null && sel.OrderBy is { Count: > 0 })
                return null;

            var source = sel.From[0];
            var tableName = source.TableName!;
            var table = schema.FindTable(tableName, source.SchemaName ?? "main");
            if (table == null)
                return null;

            var oldAccessPath = SelectQueryPlan(
                CollectWhereTerms(sel.Where),
                source.Alias ?? tableName,
                table,
                schema,
                caseSensitiveLike);
            if (!SameExecutionAccessPath(accessPath, oldAccessPath))
                return null;

            return accessPath;
        }
        catch (SatsaviException)
        {
            return null;
        }
    }

    private static QueryPlan? FindSingleTableAccessPath(PhysicalPlanNode node)
    {
        if (node.AccessPath != null &&
            node.Kind is PhysicalPlanKind.RowidSeek or
                PhysicalPlanKind.RowidRangeScan or
                PhysicalPlanKind.IndexScan or
                PhysicalPlanKind.IndexSeek or
                PhysicalPlanKind.IndexRangeScan)
        {
            return node.AccessPath;
        }

        foreach (var child in node.Children)
        {
            var accessPath = FindSingleTableAccessPath(child);
            if (accessPath != null)
                return accessPath;
        }

        return null;
    }

    private static bool SameExecutionAccessPath(QueryPlan left, QueryPlan right)
    {
        if (left.Type != right.Type)
            return false;

        if (!string.Equals(left.IndexName ?? "", right.IndexName ?? "", StringComparison.OrdinalIgnoreCase))
            return false;

        return (left.IndexPrefixTerms?.Count ?? 0) == (right.IndexPrefixTerms?.Count ?? 0);
    }
}
