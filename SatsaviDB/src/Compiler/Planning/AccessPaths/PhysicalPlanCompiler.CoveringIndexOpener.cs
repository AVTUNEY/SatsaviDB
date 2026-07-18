using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class CoveringIndexOpener
    {
        private readonly PhysicalCompileSession _session;

        public CoveringIndexOpener(PhysicalCompileSession session)
        {
            _session = session;
        }

        public bool OpenForFilteredAggregate(
            Select select,
            TableInfo table,
            QueryPlan accessPath,
            int tableCursor,
            int indexCursor,
            out CompileContext ctx,
            out IndexInfo? index)
        {
            index = _session.Schema.FindIndex(accessPath.IndexName!);
            bool covering = index != null &&
                CoveringIndexAnalyzer.CanCoverAggregate(select, table, index);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                CoveringIndexContextConfigurator.AddOverrides(ctx, table, index!, tableCursor, indexCursor);

            return covering;
        }

        public bool OpenForProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            int tableCursor,
            int indexCursor,
            out CompileContext ctx,
            out IndexInfo? index)
        {
            index = _session.Schema.FindIndex(accessPath.IndexName!);
            bool covering = index != null &&
                CoveringIndexAnalyzer.CanCoverProjection(select, table, index, projectedColumns);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                CoveringIndexContextConfigurator.AddOverrides(ctx, table, index!, tableCursor, indexCursor);

            return covering;
        }
    }
}
