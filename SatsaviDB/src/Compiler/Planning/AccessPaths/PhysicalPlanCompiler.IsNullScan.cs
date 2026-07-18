using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryEmitIsNullRowidScanProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        PhysicalCompileSession session)
    {
        if (select.Where is not { Kind: ExprKind.IsNull, Args.Count: 1 } ||
            select.Limit != null ||
            select.Offset != null ||
            select.Distinct ||
            projectedColumns.Count != 1 ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumns[0]))
        {
            return false;
        }

        var nullColumnExpr = select.Where.Args[0];
        if (!ColumnBelongsToFrom(nullColumnExpr, select.From[0], table))
            return false;

        int nullColumn = table.ColumnIndex(nullColumnExpr.Name ?? "");
        if (nullColumn < 0 || QueryPlanningHelpers.IsIntegerPrimaryKey(table.Columns[nullColumn]))
            return false;

        var b = session.Builder;
        EmitProgramHeader(b);

        const int cursor = 0;
        session.OpenReadTable(table, cursor);

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        b.AddOp3(Opcode.IsNullRowidResult, cursor, endLabel, nullColumn);
        b.AddOp2(Opcode.Goto, 0, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
        return true;
    }
}
