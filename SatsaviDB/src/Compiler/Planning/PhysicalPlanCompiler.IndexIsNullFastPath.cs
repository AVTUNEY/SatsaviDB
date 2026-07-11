using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryEmitIndexIsNullRowidProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        PhysicalCompileSession session)
    {
        if (select.Limit != null ||
            select.Offset != null ||
            select.Distinct ||
            accessPath.Type != QueryPlan.PlanType.IndexIsNull ||
            accessPath.IndexName == null ||
            accessPath.IndexPrefixTerms is { Count: > 0 } ||
            accessPath.RemainingTerms.Count != 0 ||
            BuildResidualPredicate(select.Where, accessPath.UsedTerms) != null ||
            projectedColumns.Count != 1 ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumns[0]))
        {
            return false;
        }

        var index = session.Schema.FindIndex(accessPath.IndexName);
        if (index == null ||
            index.WhereExpr != null ||
            index.Columns.Count != 1 ||
            accessPath.EqualityTerm == null ||
            !string.Equals(index.Columns[0], accessPath.EqualityTerm.Value.ColName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (needsSort && !CanStreamSingleColumnNullIndexInRowidOrder(select, table))
            return false;

        EmitProgramHeader(session.Builder);

        const int indexCursor = 0;
        session.OpenReadIndex(index.Name, indexCursor);

        var ctx = session.CreateSingleTableContext(select, table, indexCursor);
        int endLabel = session.Builder.MakeLabel();
        int loopTop = EmitIndexEqualityPosition(accessPath, indexCursor, ctx, session.Builder, endLabel);
        session.Builder.AddOp2(Opcode.IndexRowidResult, indexCursor, endLabel);
        session.Builder.AddOp2(Opcode.Goto, 0, loopTop);
        session.Builder.ResolveLabel(endLabel);
        session.Builder.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, session.Builder);
        return true;
    }

    private static bool CanStreamSingleColumnNullIndexInRowidOrder(Select select, TableInfo table)
    {
        if (select.OrderBy is not { Count: 1 } || select.OrderBy[0].Desc || select.WithTies)
            return false;

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        return orderColumn != null && QueryPlanningHelpers.IsIntegerPrimaryKey(orderColumn);
    }
}
