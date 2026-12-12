using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalOrderOutputSetup
    {
        public int SorterCursor { get; init; } = -1;
        public int SortBase { get; init; } = -1;
        public int IndexCursorForOrder { get; init; } = -1;
    }

    private sealed class PhysicalAggregateOrderOutputSetup
    {
        public int SorterCursor { get; init; } = -1;
        public int SortBase { get; init; } = -1;
    }

    private sealed class PhysicalAggregateOutputState
    {
        public bool HasOrderBy;
        public int OrderByCount;
        public int SorterCursor = -1;
        public int SortBase = -1;
        public int LimitReg = -1;
        public int OffsetReg = -1;
    }

    private static PhysicalOrderOutputSetup SetupPhysicalOrderOutput(
        Select sel,
        PhysicalResultShape resultShape,
        PhysicalOrderPlanning orderPlanning,
        CompileContext ctx,
        VdbeBuilder b,
        bool hasOrderBy,
        int nOrderBy,
        ref int cursorCount)
    {
        if (!hasOrderBy || orderPlanning.CanSkipSorter || orderPlanning.PlannedIndexProvidesOrder)
            return new PhysicalOrderOutputSetup();

        if (orderPlanning.MatchingCompositeIndex != null)
        {
            int indexCursorForOrder = cursorCount++;
            b.AllocCursor(indexCursorForOrder + 1);
            return new PhysicalOrderOutputSetup { IndexCursorForOrder = indexCursorForOrder };
        }

        int sorterCursor = cursorCount++;
        b.AllocCursor(sorterCursor + 1);
        int sortBase = ctx.AllocTemp(nOrderBy + resultShape.ColumnCount);

        var descFlags = new int[nOrderBy];
        for (int k = 0; k < nOrderBy; k++)
            descFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;

        var collFlags = new string?[nOrderBy];
        for (int k = 0; k < nOrderBy; k++)
            collFlags[k] = OrderByTermCollation(sel, sel.OrderBy![k].Expr, ctx);

        if (!sel.Distinct && SqlCompilerUtilities.TryGetTopKRowCount(
                sel.Limit, sel.Offset, sel.WithTies, out int topKRowCount))
        {
            var sortMeta = new SortMetadata
            {
                SorterCursor = sorterCursor,
                UseExternalSort = true,
                Limit = topKRowCount,
                SortColumnCount = nOrderBy,
                SortDescending = descFlags.Length > 0 && descFlags[0] == 1
            };
            b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
            b.Vdbe.SortMetadata[sorterCursor] = sortMeta;
        }

        b.AddOp4(
            Opcode.SorterOpen,
            sorterCursor,
            nOrderBy,
            0,
            new P4Union { Ai = descFlags, P = collFlags },
            P4Type.IntArray);

        return new PhysicalOrderOutputSetup
        {
            SorterCursor = sorterCursor,
            SortBase = sortBase
        };
    }

    private static string? OrderByTermCollation(Select sel, Expr term, CompileContext ctx)
    {
        if (term.Collation != null)
            return term.Collation;
        if (term.Kind == ExprKind.Lit_Int && term.IntVal >= 1 && term.IntVal <= sel.Columns.Count &&
            sel.Columns[(int)term.IntVal - 1].Expression is { } ordinalTarget)
            return ExprCompiler.GetOrderByCollation(ordinalTarget, ctx);
        if (term.Kind == ExprKind.Column && term.TableName == null)
        {
            foreach (var column in sel.Columns)
                if (column.Expression != null &&
                    SqlIdentifier.Equals(column.Alias, term.Name))
                    return ExprCompiler.GetOrderByCollation(column.Expression, ctx);
        }
        return ExprCompiler.GetOrderByCollation(term, ctx);
    }

    private static PhysicalAggregateOrderOutputSetup SetupPhysicalAggregateOrderOutput(
        Select sel,
        int columnCount,
        int orderByCount,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        int sorterCursor = cursorCount++;
        b.AllocCursor(sorterCursor + 1);

        var descFlags = new int[orderByCount];
        var collations = new string?[orderByCount];
        for (int k = 0; k < orderByCount; k++)
        {
            descFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
            collations[k] = OrderByTermCollation(sel, sel.OrderBy[k].Expr, ctx);
        }

        b.AddOp4(
            Opcode.SorterOpen,
            sorterCursor,
            orderByCount,
            0,
            new P4Union { Ai = descFlags, P = collations },
            P4Type.IntArray);

        if (!sel.Distinct && SqlCompilerUtilities.TryGetTopKRowCount(
                sel.Limit, sel.Offset, sel.WithTies, out int aggregateTopKRowCount))
        {
            var sortMeta = new SortMetadata
            {
                SorterCursor = sorterCursor,
                UseExternalSort = true,
                Limit = aggregateTopKRowCount,
                SortColumnCount = orderByCount,
                SortDescending = descFlags.Length > 0 && descFlags[0] == 1
            };
            b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
            b.Vdbe.SortMetadata[sorterCursor] = sortMeta;
        }

        return new PhysicalAggregateOrderOutputSetup
        {
            SorterCursor = sorterCursor,
            SortBase = ctx.AllocTemp(orderByCount + columnCount)
        };
    }

    private static PhysicalAggregateOutputState SetupPhysicalAggregateOutputState(
        Select sel,
        int columnCount,
        bool isStreamingGroupBy,
        bool orderByMatchesGroupBy,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        var output = new PhysicalAggregateOutputState
        {
            HasOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0,
            OrderByCount = sel.OrderBy != null ? sel.OrderBy.Count : 0
        };

        if (sel.Limit != null)
        {
            output.LimitReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(sel.Limit, output.LimitReg, ctx);
        }

        if (sel.Offset != null)
        {
            output.OffsetReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(sel.Offset, output.OffsetReg, ctx);
        }

        if (isStreamingGroupBy && orderByMatchesGroupBy)
        {
            output.HasOrderBy = false;
            output.OrderByCount = 0;
        }

        if (!output.HasOrderBy)
            return output;

        var orderOutput = SetupPhysicalAggregateOrderOutput(
            sel,
            columnCount,
            output.OrderByCount,
            ctx,
            b,
            ref cursorCount);
        output.SorterCursor = orderOutput.SorterCursor;
        output.SortBase = orderOutput.SortBase;
        return output;
    }
}
