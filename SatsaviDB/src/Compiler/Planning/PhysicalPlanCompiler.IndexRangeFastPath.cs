using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryEmitCoveringIndexRangeRowidKeyProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        PhysicalCompileSession session)
    {
        if (needsSort ||
            select.Limit != null ||
            select.Offset != null ||
            select.Distinct ||
            accessPath.Type != QueryPlan.PlanType.IndexRange ||
            accessPath.IndexName == null ||
            accessPath.IndexPrefixTerms is { Count: > 0 } ||
            accessPath.RemainingTerms.Count != 0 ||
            BuildResidualPredicate(select.Where, accessPath.UsedTerms) != null ||
            projectedColumns.Count != 2 ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumns[0]))
        {
            return false;
        }

        var index = session.Schema.FindIndex(accessPath.IndexName);
        if (index == null ||
            index.WhereExpr != null ||
            index.Columns.Count != 1 ||
            !string.Equals(projectedColumns[1].Name, index.Columns[0], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        EmitProgramHeader(session.Builder);

        const int indexCursor = 0;
        session.OpenReadIndex(index.Name, indexCursor);

        var ctx = session.CreateSingleTableContext(select, table, indexCursor);
        int endLabel = session.Builder.MakeLabel();
        int loopTop = EmitIndexRangePosition(accessPath, indexCursor, ctx, session.Builder, endLabel);
        session.Builder.AddOp3(Opcode.IndexRowidKeyResult, indexCursor, endLabel, 0);
        session.Builder.AddOp2(Opcode.Goto, 0, loopTop);
        session.Builder.ResolveLabel(endLabel);
        session.Builder.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, session.Builder);
        return true;
    }
}
