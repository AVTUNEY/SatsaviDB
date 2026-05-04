using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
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
            string cteBodySql = StatementSerializer.SelectToSql(cte.Body);
            if (processedCtes.Count > 0)
            {
                string prevPrefix = "WITH " + string.Join(", ", processedCtes.Select(pc =>
                    $"{pc.Name} AS ({StatementSerializer.SelectToSql(pc.Body)})")) + " ";
                cteBodySql = prevPrefix + cteBodySql;
            }
            b.AddOp4Str(Opcode.SubQueryEval, cteCur, 0, 0, cteBodySql);
            ctx.CteDefs[cte.Name] = (cteCur, cteTi);
            prefixParts.Add($"{cte.Name} AS ({StatementSerializer.SelectToSql(cte.Body)})");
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

        var seedOpens = new List<(int cursor, int rootPage)>();
        foreach (var fi in seedSel.From)
        {
            if (fi.TableName == null) continue;
            var srcTbl = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
            int srcCur = cursorCount++;
            b.AllocCursor(srcCur + 1);
            int srcRoot = srcTbl?.RootPage > 0 ? srcTbl.RootPage : 1;
            var srcTi = srcTbl ?? MetadataCompiler.MakeStubTable(fi.TableName);
            seedCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCur));
            seedOpens.Add((srcCur, srcRoot));
        }
        foreach (var (c, rp) in seedOpens)
            b.AddOp3(Opcode.OpenRead, c, rp, 0);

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
        int prevCountReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, scanStartReg);
        b.AddOp2(Opcode.EphCount, cteCursor, prevCountReg);

        int loopTop = b.MakeLabel();
        int loopEnd = b.MakeLabel();
        b.ResolveLabel(loopTop);
        int loopTopPc = b.Vdbe.NOp;

        int curCountReg = ctx.AllocTemp();
        b.AddOp2(Opcode.EphCount, cteCursor, curCountReg);

        b.AddOp3(Opcode.Ge, scanStartReg, loopEnd, curCountReg);

        b.AddOp2(Opcode.SCopy, curCountReg, prevCountReg);

        int innerEnd = b.MakeLabel();
        int ephSeekAddr = b.AddOp3(Opcode.EphSeekFrom, cteCursor, scanStartReg, innerEnd);

        b.Vdbe.AOp[ephSeekAddr].P5 = (ushort)prevCountReg;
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
            b.AddOp3(Opcode.OpenRead, rCur, rRoot, 0);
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

        b.AddOp2(Opcode.SCopy, prevCountReg, scanStartReg);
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

    private static void NormalizeRightJoins(Select sel)
    {
        if (sel.From.Count < 2) return;
        for (int i = 1; i < sel.From.Count; i++)
        {
            var fi = sel.From[i];
            if ((fi.Join & JoinType.Right) == 0) continue;

            var prev = sel.From[i - 1];
            sel.From[i - 1] = fi;
            sel.From[i] = prev;

            sel.From[i - 1] = new FromItem
            {
                TableName = sel.From[i - 1].TableName,
                Alias = sel.From[i - 1].Alias,
                SubSelect = sel.From[i - 1].SubSelect,
                JoinOn = sel.From[i - 1].JoinOn,
                JoinUsing = sel.From[i - 1].JoinUsing,
                ValuesList = sel.From[i - 1].ValuesList,
                ValuesColumns = sel.From[i - 1].ValuesColumns,
                SchemaName = sel.From[i - 1].SchemaName,
                Join = JoinType.None,
            };

            var newJoin = (fi.Join & ~JoinType.Right) | JoinType.Left;
            sel.From[i] = new FromItem
            {
                TableName = prev.TableName,
                Alias = prev.Alias,
                SubSelect = prev.SubSelect,
                JoinOn = fi.JoinOn,
                JoinUsing = fi.JoinUsing,
                ValuesList = prev.ValuesList,
                ValuesColumns = prev.ValuesColumns,
                SchemaName = prev.SchemaName,
                Join = newJoin,
            };
        }
    }
}
