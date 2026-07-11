namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryResolveSingleTable(
        Select select,
        DatabaseSchema schema,
        PhysicalPlanNode accessNode,
        out TableInfo table)
    {
        table = null!;
        var from = select.From[0];
        var resolved = schema.FindTable(from.TableName!, from.SchemaName ?? "main");
        if (resolved == null || resolved != accessNode.Table)
            return false;
        if (resolved.RootPage <= 0 || resolved.IsView || resolved.IsFts5 || resolved.IsRTree || resolved.IsFts5Vocab)
            return false;

        table = resolved;
        return true;
    }
}
