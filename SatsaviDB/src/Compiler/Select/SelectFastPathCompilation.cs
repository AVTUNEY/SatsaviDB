using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool TryCompileLegacyFastPath(
        Select sel,
        LegacyResultShape resultShape,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        var resultExprs = resultShape.ResultExprs;

        if (TryCompileSimpleCountStar(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
            return true;

        if (TryCompileSimpleTableAggregates(sel, resultExprs, ctx, b, cursorMap))
            return true;

        if (TryCompileThreeBucketCaseCount(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
            return true;

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingBoundedRowsSumWindow(sel, resultExprs, ctx, b, ref cursorCount))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingRankDenseRankWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingPartitionedRowNumberWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingOrderedRunningWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        return TryCompileIndexedCountGroupBy(sel, resultExprs, schema, ctx, b, ref cursorCount);
    }
}
