using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private const int CoveredIndexRowid = -1;

    private static bool TryEmitCoveredIndexProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        PhysicalCompileSession session)
    {
        if (select.Offset != null ||
            select.Distinct ||
            accessPath.IndexName == null ||
            accessPath.RemainingTerms.Count != 0 ||
            BuildResidualPredicate(select.Where, accessPath.UsedTerms) != null ||
            projectedColumns.Count == 0 ||
            accessPath.Type is not (QueryPlan.PlanType.IndexEquality or
                QueryPlan.PlanType.IndexIsNull or
                QueryPlan.PlanType.IndexRange))
        {
            return false;
        }

        var index = session.Schema.FindIndex(accessPath.IndexName);
        if (index == null ||
            index.WhereExpr != null ||
            !CoveringIndexAnalyzer.CanCoverProjection(select, table, index, projectedColumns) ||
            !TryBuildCoveredIndexProjectionSpec(table, index, projectedColumns, out var projectionSpec))
        {
            return false;
        }

        if (needsSort && !CanStreamCoveredIndexRowidOrder(select, table, index, accessPath))
            return false;

        EmitProgramHeader(session.Builder);

        const int indexCursor = 0;
        session.OpenReadIndex(index.Name, indexCursor);

        var ctx = session.CreateSingleTableContext(select, table, indexCursor);
        int endLabel = session.Builder.MakeLabel();
        var limit = EmitLimitSetup(select, ctx, session.Builder, endLabel);
        int equalityPrefixColumns = accessPath.Type == QueryPlan.PlanType.IndexRange
            ? accessPath.IndexPrefixTerms?.Count ?? 0
            : IndexSeekKeyColumnCount(accessPath);
        bool reverseScan = !needsSort &&
            TryGetRequestedIndexDirection(select, index, equalityPrefixColumns, out bool requestedReverse) &&
            requestedReverse;
        int loopTop = accessPath.Type == QueryPlan.PlanType.IndexRange
            ? EmitIndexRangePosition(accessPath, index, indexCursor, ctx, session.Builder, endLabel, reverseScan)
            : EmitIndexEqualityPosition(accessPath, indexCursor, ctx, session.Builder, endLabel, reverseScan);

        int resultOp = session.Builder.AddOp4(
            Opcode.IndexCoveredResult,
            indexCursor,
            endLabel,
            projectionSpec.Length,
            new P4Union { Ai = projectionSpec },
            P4Type.IntArray);
        session.Builder.Vdbe.AOp[resultOp].P5 = (ushort)(reverseScan ? 1 : 0);
        EmitLimitAfterRow(limit, new SortState(-1, -1, 0), session.Builder, endLabel);
        session.Builder.AddOp2(Opcode.Goto, 0, loopTop);
        session.Builder.ResolveLabel(endLabel);
        session.Builder.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, session.Builder);
        return true;
    }

    private static bool TryBuildCoveredIndexProjectionSpec(
        TableInfo table,
        IndexInfo index,
        IReadOnlyList<ColumnInfo> projectedColumns,
        out int[] projectionSpec)
    {
        projectionSpec = new int[projectedColumns.Count];

        for (int i = 0; i < projectedColumns.Count; i++)
        {
            var column = projectedColumns[i];
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            {
                projectionSpec[i] = CoveredIndexRowid;
                continue;
            }

            int indexColumn = CoveringIndexAnalyzer.FindIndexColumn(index, column.Name);
            if (indexColumn < 0 ||
                (index.ColumnExprs.Count > indexColumn && index.ColumnExprs[indexColumn] != null) ||
                (column.DefaultExpr != null && !column.IsGenerated) ||
                (column.IsGenerated && !column.IsStored))
            {
                projectionSpec = Array.Empty<int>();
                return false;
            }

            projectionSpec[i] = indexColumn;
        }

        return true;
    }

    private static bool CanStreamCoveredIndexRowidOrder(
        Select select,
        TableInfo table,
        IndexInfo index,
        QueryPlan accessPath)
    {
        if (select.OrderBy is not { Count: 1 } || select.OrderBy[0].Desc || select.WithTies)
            return false;

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        if (orderColumn == null || !QueryPlanningHelpers.IsIntegerPrimaryKey(orderColumn))
            return false;

        int equalityKeyCols = accessPath.Type switch
        {
            QueryPlan.PlanType.IndexEquality or QueryPlan.PlanType.IndexIsNull => IndexSeekKeyColumnCount(accessPath),
            _ => 0,
        };

        if (equalityKeyCols <= 0 || equalityKeyCols != index.Columns.Count)
            return false;

        for (int i = 0; i < equalityKeyCols; i++)
            if (index.Descending.Count > i && index.Descending[i])
                return false;

        return true;
    }
}
