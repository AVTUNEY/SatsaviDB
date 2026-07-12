namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryMatchSimpleProjectionAccess(
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind,
        out bool needsSort)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;
        needsSort = false;
        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var child = node.Children[0];
        if (child.Kind == PhysicalPlanKind.Limit)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.Sort)
        {
            if (child.Children.Count != 1)
                return false;

            needsSort = true;
            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.Distinct)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.Filter)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        return TryMatchAccessNode(child, out accessNode, out accessKind);
    }

    private static bool TryMatchAccessNode(
        PhysicalPlanNode child,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;

        if (child.Kind == PhysicalPlanKind.TableScan && child.Table != null)
        {
            accessNode = child;
            accessKind = AccessKind.TableScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidSeek &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidEquality &&
            child.AccessPath.EqualityTerm != null)
        {
            accessNode = child;
            accessKind = AccessKind.RowidSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidRange &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.RowidRangeScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.FullScan &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexSeek &&
            child.Table != null &&
            child.AccessPath?.Type is QueryPlan.PlanType.IndexEquality or QueryPlan.PlanType.IndexIsNull &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexRange &&
            child.AccessPath.IndexName != null &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.IndexRangeScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexMultiPointScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexMultiPoint &&
            child.AccessPath.IndexName != null &&
            child.AccessPath.InValues is { Count: > 0 })
        {
            accessNode = child;
            accessKind = AccessKind.IndexMultiPointScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexLikePrefixRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
            child.AccessPath.IndexName != null &&
            child.AccessPath.LikePrefixes is { Count: > 0 })
        {
            accessNode = child;
            accessKind = AccessKind.IndexLikePrefixRangeScan;
            return true;
        }

        return false;
    }
}
