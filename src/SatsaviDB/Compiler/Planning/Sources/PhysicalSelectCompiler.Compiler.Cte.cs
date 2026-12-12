using System.Numerics;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompileRecursiveCounterMax(Select sel, VdbeBuilder b, CompileContext ctx, int initAddr)
    {
        if (sel.Ctes == null ||
            sel.Ctes.Count != 1 ||
            sel.From.Count != 1 ||
            sel.Columns.Count != 1 ||
            sel.Where != null ||
            sel.GroupBy != null ||
            sel.Having != null ||
            sel.OrderBy != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.Distinct)
        {
            return false;
        }

        var cte = sel.Ctes[0];
        var from = sel.From[0];
        if (!string.Equals(from.TableName, cte.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryGetMaxColumn(sel.Columns[0].Expression, out var maxColumn))
            return false;

        string cteColumnName = cte.ColumnNames is { Count: > 0 }
            ? cte.ColumnNames[0]
            : maxColumn;
        if (!string.Equals(maxColumn, cteColumnName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryGetRecursiveCounterSpec(cte, cteColumnName, out long seed, out long step, out long bound, out bool inclusive))
            return false;

        if (!TryComputeRecursiveCounterMax(seed, step, bound, inclusive, out long max))
            return false;
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
        int resultReg = ctx.AllocTemp();
        EmitRecursiveCounterInteger(b, resultReg, max);
        b.AddOp2(Opcode.ResultRow, resultReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, $"MAX({maxColumn})");
        return true;
    }

    private static bool TryCompileRecursiveCounterSum(Select sel, VdbeBuilder b, CompileContext ctx, int initAddr)
    {
        if (sel.Ctes == null ||
            sel.Ctes.Count != 1 ||
            sel.From.Count != 1 ||
            sel.Columns.Count != 1 ||
            sel.Where != null ||
            sel.GroupBy != null ||
            sel.Having != null ||
            sel.OrderBy != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.Distinct)
        {
            return false;
        }

        var cte = sel.Ctes[0];
        var from = sel.From[0];
        if (!string.Equals(from.TableName, cte.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        string cteColumnName = cte.ColumnNames is { Count: > 0 }
            ? cte.ColumnNames[0]
            : "";
        if (cteColumnName.Length == 0 ||
            !TryGetRecursiveCounterSumKind(sel.Columns[0].Expression, cteColumnName, out bool square) ||
            !TryGetRecursiveCounterSpec(cte, cteColumnName, out long seed, out long step, out long bound, out bool inclusive) ||
            !TryComputeRecursiveCounterSum(seed, step, bound, inclusive, square, out long sum))
        {
            return false;
        }

        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
        int resultReg = ctx.AllocTemp();
        EmitRecursiveCounterInteger(b, resultReg, sum);
        b.AddOp2(Opcode.ResultRow, resultReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, square ? $"SUM({cteColumnName} * {cteColumnName})" : $"SUM({cteColumnName})");
        return true;
    }

    private static bool TryGetRecursiveCounterSumKind(Expr? expr, string columnName, out bool square)
    {
        square = false;
        if (expr?.Kind != ExprKind.Function ||
            !string.Equals(expr.Name, "SUM", StringComparison.OrdinalIgnoreCase) ||
            expr.Args == null ||
            expr.Args.Count != 1)
        {
            return false;
        }

        var arg = expr.Args[0];
        if (ExprIsColumn(arg, columnName))
            return true;

        if (arg.Kind == ExprKind.Binary &&
            string.Equals(arg.Name, "*", StringComparison.Ordinal) &&
            arg.Args is { Count: 2 } &&
            ExprIsColumn(arg.Args[0], columnName) &&
            ExprIsColumn(arg.Args[1], columnName))
        {
            square = true;
            return true;
        }

        return false;
    }

    private static bool TryCompileRecursiveCounterProjection(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        int initAddr)
    {
        if (sel.Ctes == null ||
            sel.Ctes.Count != 1 ||
            sel.From.Count != 1 ||
            sel.Columns.Count == 0 ||
            sel.Where != null ||
            sel.GroupBy != null ||
            sel.Having != null ||
            sel.OrderBy != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.Distinct)
        {
            return false;
        }

        CteDefinition cte = sel.Ctes[0];
        if (!string.Equals(sel.From[0].TableName, cte.Name,
                StringComparison.OrdinalIgnoreCase))
            return false;

        string columnName = cte.ColumnNames is { Count: 1 }
            ? cte.ColumnNames[0]
            : string.Empty;
        if (columnName.Length == 0 ||
            !TryGetRecursiveCounterSpec(cte, columnName,
                out long seed, out long step, out long bound, out bool inclusive) ||
            step is < int.MinValue or > int.MaxValue)
        {
            return false;
        }

        var squareColumns = new bool[sel.Columns.Count];
        bool hasSquare = false;
        for (int i = 0; i < sel.Columns.Count; i++)
        {
            Expr? expression = sel.Columns[i].Expression;
            if (expression != null && ExprIsColumn(expression, columnName))
                continue;
            if (expression?.Kind == ExprKind.Binary &&
                string.Equals(expression.Name, "*", StringComparison.Ordinal) &&
                expression.Args is { Count: 2 } &&
                ExprIsColumn(expression.Args[0], columnName) &&
                ExprIsColumn(expression.Args[1], columnName))
            {
                squareColumns[i] = true;
                hasSquare = true;
                continue;
            }
            return false;
        }
        if (!hasSquare)
            return false;

        if (!TryComputeRecursiveCounterMax(seed, step, bound, inclusive, out long last))
            return false;
        if (hasSquare)
        {
            BigInteger magnitude = BigInteger.Max(
                BigInteger.Abs(new BigInteger(seed)),
                BigInteger.Abs(new BigInteger(last)));
            if (magnitude * magnitude > long.MaxValue)
                return false;
        }

        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
        int counterReg = ctx.AllocTemp();
        int lastReg = ctx.AllocTemp();
        int resultBase = ctx.AllocTemp(sel.Columns.Count);
        EmitRecursiveCounterInteger(b, counterReg, seed);
        EmitRecursiveCounterInteger(b, lastReg, last);

        int loopTop = b.Vdbe.NOp;
        for (int i = 0; i < sel.Columns.Count; i++)
        {
            if (squareColumns[i])
                b.AddOp3(Opcode.Multiply, counterReg, counterReg, resultBase + i);
            else
                b.AddOp2(Opcode.SCopy, counterReg, resultBase + i);
        }
        b.AddOp2(Opcode.ResultRow, resultBase, sel.Columns.Count);
        int endLabel = b.MakeLabel();
        b.AddOp3(Opcode.Ge, counterReg, endLabel, lastReg);
        b.AddOp2(Opcode.AddImm, counterReg, checked((int)step));
        b.AddOp2(Opcode.Goto, 0, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(sel.Columns.Count);
        for (int i = 0; i < sel.Columns.Count; i++)
        {
            string name = sel.Columns[i].Alias ??
                (squareColumns[i] ? $"{columnName} * {columnName}" : columnName);
            b.SetColName(i, 0, name);
        }
        return true;
    }

    private static bool TryComputeRecursiveCounterSum(
        long seed,
        long step,
        long bound,
        bool inclusive,
        bool square,
        out long sum)
    {
        sum = 0;
        var first = new BigInteger(seed);
        var delta = new BigInteger(step);
        var limit = new BigInteger(bound);
        BigInteger count;

        if (inclusive)
            count = first > limit ? BigInteger.One : (limit - first) / delta + 2;
        else
            count = first >= limit ? BigInteger.One : (limit - first - BigInteger.One) / delta + 2;

        var last = first + (count - BigInteger.One) * delta;
        if (last < long.MinValue || last > long.MaxValue)
            return false;

        var kSum = count * (count - BigInteger.One) / 2;
        BigInteger value;

        if (square)
        {
            var maxMagnitude = BigInteger.Max(BigInteger.Abs(first), BigInteger.Abs(last));
            if (maxMagnitude * maxMagnitude > long.MaxValue)
                return false;

            var kSquareSum = count * (count - BigInteger.One) * (2 * count - BigInteger.One) / 6;
            value = count * first * first + 2 * first * delta * kSum + delta * delta * kSquareSum;
        }
        else
        {
            value = count * first + delta * kSum;
        }

        if (value < long.MinValue || value > long.MaxValue)
            return false;

        sum = (long)value;
        return true;
    }

    private static bool TryGetMaxColumn(Expr? expr, out string columnName)
    {
        columnName = "";
        if (expr?.Kind != ExprKind.Function ||
            !string.Equals(expr.Name, "MAX", StringComparison.OrdinalIgnoreCase) ||
            expr.Args == null ||
            expr.Args.Count != 1 ||
            expr.Args[0].Kind != ExprKind.Column ||
            string.IsNullOrEmpty(expr.Args[0].Name))
        {
            return false;
        }

        columnName = expr.Args[0].Name!;
        return true;
    }

    private static bool TryGetRecursiveCounterSpec(
        CteDefinition cte,
        string columnName,
        out long seed,
        out long step,
        out long bound,
        out bool inclusive)
    {
        seed = 0;
        step = 0;
        bound = 0;
        inclusive = false;

        var recursive = cte.Body;
        var seedSelect = recursive.Prior;
        if (recursive.CompoundOp != CompoundOp.UnionAll ||
            seedSelect == null ||
            seedSelect.Columns.Count != 1 ||
            seedSelect.Columns[0].Expression?.Kind != ExprKind.Lit_Int ||
            seedSelect.From.Count != 0 ||
            seedSelect.Where != null ||
            recursive.Columns.Count != 1 ||
            recursive.From.Count != 1 ||
            !string.Equals(recursive.From[0].TableName, cte.Name, StringComparison.OrdinalIgnoreCase) ||
            recursive.Limit != null || recursive.Offset != null || recursive.OrderBy != null ||
            seedSelect.Limit != null || seedSelect.Offset != null || seedSelect.OrderBy != null)
        {
            return false;
        }

        var seedExpr = seedSelect.Columns[0].Expression;
        if (seedExpr == null)
            return false;

        seed = seedExpr.IntVal;

        if (!TryGetColumnPlusLiteral(recursive.Columns[0].Expression, columnName, out step) ||
            step <= 0 ||
            !TryGetCounterUpperBound(recursive.Where, columnName, out bound, out inclusive))
        {
            return false;
        }

        return true;
    }

    private static bool TryGetColumnPlusLiteral(Expr? expr, string columnName, out long step)
    {
        step = 0;
        if (expr?.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "+", StringComparison.Ordinal) ||
            expr.Args == null ||
            expr.Args.Count != 2)
        {
            return false;
        }

        if (ExprIsColumn(expr.Args[0], columnName) && expr.Args[1].Kind == ExprKind.Lit_Int)
        {
            step = expr.Args[1].IntVal;
            return true;
        }

        if (expr.Args[0].Kind == ExprKind.Lit_Int && ExprIsColumn(expr.Args[1], columnName))
        {
            step = expr.Args[0].IntVal;
            return true;
        }

        return false;
    }

    private static bool TryGetCounterUpperBound(Expr? expr, string columnName, out long bound, out bool inclusive)
    {
        bound = 0;
        inclusive = false;
        if (expr?.Kind != ExprKind.Binary ||
            expr.Args == null ||
            expr.Args.Count != 2 ||
            !ExprIsColumn(expr.Args[0], columnName) ||
            expr.Args[1].Kind != ExprKind.Lit_Int)
        {
            return false;
        }

        if (string.Equals(expr.Name, "<", StringComparison.Ordinal))
        {
            bound = expr.Args[1].IntVal;
            return true;
        }

        if (string.Equals(expr.Name, "<=", StringComparison.Ordinal))
        {
            bound = expr.Args[1].IntVal;
            inclusive = true;
            return true;
        }

        return false;
    }

    private static bool ExprIsColumn(Expr expr, string columnName)
        => expr.Kind == ExprKind.Column &&
           string.Equals(expr.Name, columnName, StringComparison.OrdinalIgnoreCase);

    private static bool TryComputeRecursiveCounterMax(long seed, long step, long bound, bool inclusive, out long max)
    {
        max = seed;
        Int128 last;
        if (inclusive)
            last = seed > bound ? seed : seed + ((((Int128)bound - seed) / step) + 1) * step;
        else
            last = seed >= bound ? seed : seed + ((((Int128)bound - seed - 1) / step) + 1) * step;
        if (last > long.MaxValue || last < long.MinValue)
            return false;
        max = (long)last;
        return true;
    }

    private static void EmitRecursiveCounterInteger(VdbeBuilder b, int targetReg, long value)
    {
        if (value is >= int.MinValue and <= int.MaxValue)
        {
            b.AddOp2(Opcode.Integer, (int)value, targetReg);
            return;
        }

        b.AddOp4(Opcode.Int64, 0, targetReg, 0, new P4Union { I64 = value }, P4Type.Int64);
    }

    internal static void SetupDmlCtes(List<CteDefinition> ctes, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
    {
        var processedCtes = new List<CteDefinition>();
        var prefixParts = new System.Collections.Generic.List<string>();
        for (int ci = 0; ci < ctes.Count; ci++)
        {
            var cte = ctes[ci];
            int cteCur = cteCursorBase + ci;
            b.AllocCursor(cteCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCur, 0);
            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);
            MetadataCompiler.ApplyResultAffinities(cteTi, cte.Body, schema);
            string cteBodySql = StatementSerializer.SelectToSql(cte.Body);
            if (processedCtes.Count > 0)
            {
                string prevPrefix = "WITH " + string.Join(", ", processedCtes.Select(StatementSerializer.CteToSql)) + " ";
                cteBodySql = prevPrefix + cteBodySql;
            }
            b.AddOp4Str(Opcode.SubQueryEval, cteCur, 0, 0, cteBodySql);
            ctx.CteDefs[cte.Name] = (cteCur, cteTi);
            prefixParts.Add(StatementSerializer.CteToSql(cte));
            processedCtes.Add(cte);
        }
        if (prefixParts.Count > 0)
            ctx.CtePrefix = "WITH " + string.Join(", ", prefixParts) + " ";
    }

    private static void CompileRecursiveCte(
        CteDefinition cte,
        VdbeBuilder b,
        DatabaseSchema schema,
        CompileContext ctx,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        var seedSel = cte.Body.Prior!;
        var recSel = cte.Body;
        int nCteCols = cte.ColumnNames?.Count ?? 0;

        int cteCursor = cursorCount++;
        b.AllocCursor(cteCursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);

        var cteTi = new TableInfo { Name = cte.Name, Schema = "main" };
        var seedCtx = new CompileContext { Builder = b, Schema = schema };

        var seedOpens = new List<(int cursor, int rootPage, TableInfo table)>();
        foreach (var fi in seedSel.From)
        {
            if (fi.TableName == null) continue;
            var srcTbl = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
            int srcCur = cursorCount++;
            b.AllocCursor(srcCur + 1);
            int srcRoot = srcTbl?.RootPage > 0 ? srcTbl.RootPage : 1;
            var srcTi = srcTbl ?? MetadataCompiler.MakeStubTable(fi.TableName);
            seedCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCur));
            seedOpens.Add((srcCur, srcRoot, srcTi));
        }
        foreach (var (c, rp, openTable) in seedOpens)
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, c, rp, openTable);

        var seedCols = ExpandResultColumns(seedSel.Columns, seedCtx);
        if (nCteCols == 0) nCteCols = seedCols.Count;
        for (int i = 0; i < nCteCols; i++)
            cteTi.Columns.Add(new ColumnInfo
            {
                Name = (cte.ColumnNames != null && i < cte.ColumnNames.Count)
                            ? cte.ColumnNames[i]
                            : (seedCols.Count > i
                                ? (seedCols[i].Alias ?? ExprToName(seedCols[i].Expression) ?? $"c{i}")
                                : $"c{i}"),
                Index = i
            });

        ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

        int cteRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, cteRowidReg);
        int rowLimitReg = -1;
        if (recSel.Limit is { Kind: ExprKind.Lit_Int, IntVal: >= 0 } rowLimit)
        {
            rowLimitReg = ctx.AllocTemp();
            EmitRecursiveCounterInteger(b, rowLimitReg, rowLimit.IntVal);
        }
        int loopEnd = b.MakeLabel();

        var seedEndLabels = new List<int>();
        var seedLoopTops = new List<int>();
        for (int i = 0; i < seedOpens.Count; i++)
        {
            int endL = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, seedOpens[i].cursor, endL);
            seedEndLabels.Add(endL);
            seedLoopTops.Add(b.Vdbe.NOp);
        }

        int seedSkipL = b.MakeLabel();
        if (seedSel.Where != null)
        {
            int wcReg = seedCtx.AllocTemp();
            ExprCompiler.Compile(seedSel.Where, wcReg, seedCtx);
            b.AddOp2(Opcode.IfNot, wcReg, seedSkipL);
        }

        int seedBase = seedCtx.AllocTemp(Math.Max(nCteCols, 1));
        for (int i = 0; i < seedCols.Count && i < nCteCols; i++)
            ExprCompiler.Compile(seedCols[i].Expression!, seedBase + i, seedCtx);

        int seedRecReg = seedCtx.AllocTemp();
        if (rowLimitReg >= 0)
            b.AddOp3(Opcode.Ge, cteRowidReg, seedSkipL, rowLimitReg);
        b.AddOp2(Opcode.AddImm, cteRowidReg, 1);
        b.AddOp3(Opcode.MakeRecord, seedBase, Math.Max(nCteCols, 1), seedRecReg);
        b.AddOp3(Opcode.Insert, cteCursor, seedRecReg, cteRowidReg);

        b.ResolveLabel(seedSkipL);
        for (int i = seedOpens.Count - 1; i >= 0; i--)
        {
            b.AddOp2(Opcode.Next, seedOpens[i].cursor, seedLoopTops[i]);
            b.ResolveLabel(seedEndLabels[i]);
        }

        int scanStartReg = ctx.AllocTemp();
        int frontierEndReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, scanStartReg);
        b.AddOp2(Opcode.SCopy, cteRowidReg, frontierEndReg);

        int loopTop = b.MakeLabel();
        b.ResolveLabel(loopTop);
        int loopTopPc = b.Vdbe.NOp;

        b.AddOp3(Opcode.Ge, scanStartReg, loopEnd, frontierEndReg);

        int innerEnd = b.MakeLabel();
        int ephSeekAddr = b.AddOp3(Opcode.EphSeekFrom, cteCursor, scanStartReg, innerEnd);

        b.Vdbe.AOp[ephSeekAddr].P5 = (ushort)frontierEndReg;
        int innerTop = b.Vdbe.NOp;

        var recCtx = new CompileContext(ctx);

        recCtx.Tables = new List<(string?, TableInfo, int)>(ctx.Tables);
        bool replaced = false;
        for (int i = 0; i < recCtx.Tables.Count; i++)
        {
            var (a, ti, _) = recCtx.Tables[i];
            if (string.Equals(a, cte.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ti.Name, cte.Name, StringComparison.OrdinalIgnoreCase))
            { recCtx.Tables[i] = (a, cteTi, cteCursor); replaced = true; break; }
        }
        if (!replaced)
            recCtx.Tables.Add((cte.Name, cteTi, cteCursor));

        var recExtraOpens = new List<(int cursor, int rootPage)>();
        var recLoopEnds = new List<int>();
        var recLoopTops = new List<int>();
        var recJoinConds = new List<Expr?>();
        for (int i = 0; i < recSel.From.Count; i++)
        {
            var rfi = recSel.From[i];
            if (rfi.TableName == null) continue;
            if (string.Equals(rfi.TableName, cte.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(rfi.Alias, cte.Name, StringComparison.OrdinalIgnoreCase))
            {

                string cteAlias = rfi.Alias ?? rfi.TableName;
                bool aliasExists = recCtx.Tables.Exists(t =>
                    string.Equals(t.Item1, cteAlias, StringComparison.OrdinalIgnoreCase));
                if (!aliasExists)
                    recCtx.Tables.Add((cteAlias, cteTi, cteCursor));
                recJoinConds.Add(rfi.JoinOn);
                recExtraOpens.Add((-1, -1));
                recLoopEnds.Add(-1);
                recLoopTops.Add(-1);
                continue;
            }
            var rTbl = schema.FindTable(rfi.TableName, rfi.SchemaName ?? "main");
            int rCur = cursorCount++;
            b.AllocCursor(rCur + 1);
            int rRoot = rTbl?.RootPage > 0 ? rTbl.RootPage : 1;
            var rTi = rTbl ?? MetadataCompiler.MakeStubTable(rfi.TableName);
            recCtx.Tables.Add((rfi.Alias ?? rfi.TableName, rTi, rCur));
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, rCur, rRoot, rTi);
            recExtraOpens.Add((rCur, rRoot));
            recJoinConds.Add(rfi.JoinOn);
            int rEnd = b.MakeLabel();
            recLoopEnds.Add(rEnd);
            recLoopTops.Add(-1);
        }

        for (int i = 0; i < recExtraOpens.Count; i++)
        {
            var (rCur2, _) = recExtraOpens[i];
            if (rCur2 < 0) continue;
            int recEndL = recLoopEnds[i];
            b.AddOp2(Opcode.Rewind, rCur2, recEndL);
            recLoopTops[i] = b.Vdbe.NOp;
        }

        int recSkipL = b.MakeLabel();

        for (int i = 0; i < recJoinConds.Count; i++)
        {
            var rfi = recSel.From.Count > i ? recSel.From[i] : null;
            if (recJoinConds[i] == null) continue;
            if (rfi != null && (string.Equals(rfi.TableName, cte.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(rfi.Alias, cte.Name, StringComparison.OrdinalIgnoreCase))) continue;
            int jcReg = recCtx.AllocTemp();
            ExprCompiler.Compile(recJoinConds[i]!, jcReg, recCtx);
            b.AddOp2(Opcode.IfNot, jcReg, recSkipL);
        }

        for (int i = 0; i < recJoinConds.Count; i++)
        {
            var rfi = recSel.From.Count > i ? recSel.From[i] : null;
            if (recJoinConds[i] == null) continue;
            if (rfi == null || (!string.Equals(rfi.TableName, cte.Name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(rfi.Alias, cte.Name, StringComparison.OrdinalIgnoreCase))) continue;
            int jcReg2 = recCtx.AllocTemp();
            ExprCompiler.Compile(recJoinConds[i]!, jcReg2, recCtx);
            b.AddOp2(Opcode.IfNot, jcReg2, recSkipL);
        }
        if (recSel.Where != null)
        {
            int wReg = recCtx.AllocTemp();
            ExprCompiler.Compile(recSel.Where, wReg, recCtx);
            b.AddOp2(Opcode.IfNot, wReg, recSkipL);
        }

        var recCols = ExpandResultColumns(recSel.Columns, recCtx);
        int recBase = recCtx.AllocTemp(Math.Max(nCteCols, 1));
        for (int i = 0; i < recCols.Count && i < nCteCols; i++)
            ExprCompiler.Compile(recCols[i].Expression!, recBase + i, recCtx);

        int recRecReg = recCtx.AllocTemp();
        if (rowLimitReg >= 0)
            b.AddOp3(Opcode.Ge, cteRowidReg, loopEnd, rowLimitReg);
        b.AddOp2(Opcode.AddImm, cteRowidReg, 1);
        b.AddOp3(Opcode.MakeRecord, recBase, Math.Max(nCteCols, 1), recRecReg);
        b.AddOp3(Opcode.Insert, cteCursor, recRecReg, cteRowidReg);

        b.ResolveLabel(recSkipL);

        for (int i = recExtraOpens.Count - 1; i >= 0; i--)
        {
            var (rCur2, _) = recExtraOpens[i];
            if (rCur2 < 0 || recLoopTops[i] < 0) continue;
            b.AddOp2(Opcode.Next, rCur2, recLoopTops[i]);
            b.ResolveLabel(recLoopEnds[i]);
        }

        b.AddOp2(Opcode.Next, cteCursor, innerTop);
        b.ResolveLabel(innerEnd);

        b.AddOp2(Opcode.SCopy, frontierEndReg, scanStartReg);
        b.AddOp2(Opcode.SCopy, cteRowidReg, frontierEndReg);
        b.AddOp2(Opcode.Goto, 0, loopTopPc);
        b.ResolveLabel(loopEnd);

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, ti, oldCursor) = ctx.Tables[i];
            if (string.Equals(ti.Name, cte.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(alias, cte.Name, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Tables[i] = (alias, cteTi, cteCursor);
                for (int j = 0; j < cursorMap.Count; j++)
                    if (cursorMap[j].cursor == oldCursor)
                    { cursorMap[j] = (cteCursor, cursorMap[j].endLabel); break; }
            }
        }
    }

}
