using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static class SelectCompiler
{
    public static SatsaviStatement Compile(Statement stmt, DatabaseSchema schema, StringInterningPool? pool = null)
    {
        var vdbe = new VdbeType { ZSql = stmt.GetType().Name };
        var b = new VdbeBuilder(vdbe);

        switch (stmt)
        {
            case Select sel:
                CompileSelect(sel, b, schema, pool);
                break;
            case InsertStmt ins:
                DmlCompiler.Compile(ins, b, schema);
                break;
            case UpdateStmt upd:
                DmlCompiler.Compile(upd, b, schema);
                break;
            case DeleteStmt del:
                DmlCompiler.Compile(del, b, schema);
                break;
            case CreateTableStmt ct:
                DdlCompiler.Compile(ct, b, schema);
                break;
            case DropTableStmt dt:
                DdlCompiler.Compile(dt, b, schema);
                break;
            case CreateIndexStmt ci:
                DdlCompiler.Compile(ci, b, schema);
                break;
            case DropIndexStmt di:
                DdlCompiler.Compile(di, b, schema);
                break;
            case BeginStmt beg:
                TclCompiler.Compile(beg, b);
                break;
            case CommitStmt cs:
                TclCompiler.Compile(cs, b);
                break;
            case RollbackStmt rb:
                TclCompiler.Compile(rb, b);
                break;
            case SavepointStmt sp:
                TclCompiler.Compile(sp, b);
                break;
            case ReleaseStmt rel:
                TclCompiler.Compile(rel, b);
                break;
            case PragmaStmt pr:
                PragmaCompiler.Compile(pr, b, schema);
                break;
            case ExplainStmt ex:
                return CompileExplain(ex, schema);
            case AlterTableStmt alt:
                DdlCompiler.Compile(alt, b, schema);
                break;
            case CreateTriggerStmt ct2:
                TriggerCompiler.Compile(ct2, b, schema);
                break;
            case DropTriggerStmt dt2:
                TriggerCompiler.Compile(dt2, b, schema);
                break;
            case AttachStmt att:
                {
                    string filename = att.FileName is Expr fnExpr && fnExpr.Kind == ExprKind.Lit_String
                        ? fnExpr.StrVal ?? "" : "";
                    string schemaName = att.SchemaName ?? "aux";
                    b.AddOp4Str(Opcode.AttachDb, 0, 0, 0, $"{filename}|||{schemaName}");
                    b.AddOp0(Opcode.Halt);
                    break;
                }
            case DetachStmt det:
                {
                    b.AddOp4Str(Opcode.DetachDb, 0, 0, 0, det.SchemaName ?? "");
                    b.AddOp0(Opcode.Halt);
                    break;
                }
            case VacuumStmt:
                b.AddOp0(Opcode.Vacuum);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                break;
            case AnalyzeStmt ana:
                MetadataCompiler.Compile(ana, b, schema);
                break;
            case ReindexStmt rei:
                MetadataCompiler.Compile(rei, b, schema);
                break;
            case CreateVirtualTableStmt cvt:
                MetadataCompiler.Compile(cvt, b, schema);
                break;
            default:
                b.AddOp0(Opcode.Halt);
                break;
        }

        b.FinalizeProgram();
        return new SatsaviStatement(vdbe);
    }


    private static bool IsAggCall(Expr? e) => SqlCompilerUtilities.IsAggCall(e);
    private static bool ContainsAggCall(Expr? e) => SqlCompilerUtilities.ContainsAggCall(e);
    private static void CollectAggCalls(Expr? expr, List<Expr> result) => SqlCompilerUtilities.CollectAggCalls(expr, result);

    private static void CompileSelect(Select sel, VdbeBuilder b, DatabaseSchema schema, StringInterningPool? pool)
    {

        if (sel.Prior != null)
        {
            CompoundSelectCompiler.Compile(sel, b, schema);
            return;
        }

        sel = QueryOptimizer.Optimize(sel);

        NormalizeRightJoins(sel);

        int initAddr = b.AddOp1(Opcode.Init, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };

        int cursorCount = 0;
        var cursorMap = new List<(int cursor, int endLabel)>();

        var pendingOpens = new List<(int cursor, int rootPage, string alias, TableInfo ti)>();
        var pendingValues = new List<(int cursor, List<List<Expr>> rows, int nCols)>();
        var pendingTvfs = new List<(int cursor, string funcName, List<Expr> args, string alias, TableInfo ti)>();
        var pendingSubSelects = new List<(int cursor, Select subSel)>();

        var cteNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sel.Ctes != null)
            foreach (var cte in sel.Ctes) cteNameSet.Add(cte.Name);

        foreach (var fromItem in sel.From)
        {
            if (fromItem.ValuesList != null)
            {

                int vCursor = cursorCount++;
                int nValCols = fromItem.ValuesList.Count > 0 ? fromItem.ValuesList[0].Count : 1;
                var vColNames = fromItem.ValuesColumns;
                var vTi = new TableInfo { Name = fromItem.Alias ?? "__values", Schema = "main" };
                for (int ci = 0; ci < nValCols; ci++)
                    vTi.Columns.Add(new ColumnInfo
                    {
                        Name = (vColNames != null && ci < vColNames.Count) ? vColNames[ci] : $"column{ci + 1}",
                        Index = ci
                    });
                ctx.Tables.Add((fromItem.Alias ?? "__values", vTi, vCursor));
                int vEndLabel = b.MakeLabel();
                cursorMap.Add((vCursor, vEndLabel));
                pendingOpens.Add((vCursor, -2, fromItem.Alias ?? "__values", vTi));
                pendingValues.Add((vCursor, fromItem.ValuesList, nValCols));
            }
            else if (fromItem.TableName != null)
            {
                bool isCte = cteNameSet.Contains(fromItem.TableName);
                var table = !isCte ? schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main") : null;
                int cursor = cursorCount++;

                string alias = fromItem.Alias ?? fromItem.TableName;

                if (!isCte && table != null && table.IsView && !string.IsNullOrEmpty(table.ViewSql))
                {
                    var viewSelect = new Parser(table.ViewSql, pool).ParseSelect();
                    var subTi = MetadataCompiler.MakeSubSelectTableInfo(alias, viewSelect);
                    ctx.Tables.Add((alias, subTi, cursor));
                    int endLabel = b.MakeLabel();
                    cursorMap.Add((cursor, endLabel));
                    pendingOpens.Add((cursor, -1, alias, subTi));
                    pendingSubSelects.Add((cursor, viewSelect));
                }
                else
                {
                    if (!isCte && table == null)
                        throw new SatsaviException($"no such table: {fromItem.TableName}");
                    int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
                    var ti = table ?? MetadataCompiler.MakeStubTable(fromItem.TableName);
                    ctx.Tables.Add((alias, ti, cursor));
                    int endLabel = b.MakeLabel();
                    cursorMap.Add((cursor, endLabel));
                    if (!isCte)
                        pendingOpens.Add((cursor, rootPage, alias, ti));
                }

            }
            else if (fromItem.SubSelect != null)
            {
                int cursor = cursorCount++;

                var subTi = MetadataCompiler.MakeSubSelectTableInfo(fromItem.Alias ?? "__sub", fromItem.SubSelect);
                ctx.Tables.Add((fromItem.Alias, subTi, cursor));
                int endLabel = b.MakeLabel();
                cursorMap.Add((cursor, endLabel));
                pendingOpens.Add((cursor, -1, fromItem.Alias, subTi));
                pendingSubSelects.Add((cursor, fromItem.SubSelect));
            }
            else if (fromItem.FuncName != null)
            {

                int cursor = cursorCount++;
                string tvfAlias = fromItem.Alias ?? fromItem.FuncName;
                var tvfTi = MetadataCompiler.MakeTvfTableInfo(fromItem.FuncName, tvfAlias);
                ctx.Tables.Add((tvfAlias, tvfTi, cursor));
                int endLabel = b.MakeLabel();
                cursorMap.Add((cursor, endLabel));

                pendingTvfs.Add((cursor, fromItem.FuncName, fromItem.FuncArgs ?? new List<Expr>(), tvfAlias, tvfTi));
            }
        }

        b.JumpHere(initAddr);

        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        if (sel.Ctes != null)
        {
            var processedCteDefs = new List<CteDefinition>();
            foreach (var cte in sel.Ctes)
            {

                bool isRecursive = cte.Body.CompoundOp == CompoundOp.UnionAll
                    && cte.Body.Prior != null
                    && cte.Body.From.Any(f =>
                        string.Equals(f.TableName, cte.Name, StringComparison.OrdinalIgnoreCase));

                if (isRecursive)
                {
                    CompileRecursiveCte(cte, b, schema, ctx, ref cursorCount, cursorMap);
                    processedCteDefs.Add(cte);
                    continue;
                }

                int cteCursor = cursorCount++;
                b.AllocCursor(cteCursor + 1);
                b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);


                var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);



                string cteBodySql = StatementSerializer.SelectToSql(cte.Body);

                if (processedCteDefs.Count > 0)
                {
                    var withParts = processedCteDefs
                        .Select(pc => $"{pc.Name} AS ({StatementSerializer.SelectToSql(pc.Body)})");
                    string withStr = string.Join(", ", withParts);
                    if (!string.IsNullOrEmpty(withStr))
                        cteBodySql = "WITH " + withStr + " " + cteBodySql;
                }
                b.AddOp4Str(Opcode.SubQueryEval, cteCursor, 0, 0, cteBodySql);

                ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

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
                processedCteDefs.Add(cte);
            }
        }

        foreach (var (cursor, rootPage, alias, ti) in pendingOpens)
        {

            b.AllocCursor(cursor + 1);
            if (ti.IsFts5 || ti.IsRTree || ti.IsFts5Vocab)
                b.AddOp4Str(Opcode.OpenRead, cursor, 0, 0, ti.Name);
            else if (rootPage >= 0)
            {
                bool isAttached = !string.Equals(ti.Schema, "main", StringComparison.OrdinalIgnoreCase);
                if (isAttached)
                    b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{ti.Schema}.{ti.Name}");
                else
                    b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
            }
            else
                b.AddOp2(Opcode.OpenEphemeral, cursor, 0);
        }

        var rTreeCursors = pendingOpens
            .Where(p => p.ti.IsRTree)
            .ToDictionary(p => p.cursor, p => (p.ti, p.alias));

        foreach (var (vCur, rows, nvc) in pendingValues)
        {
            int vRowidReg = b.AllocReg(1);
            int vRecReg = b.AllocReg(1);
            int vColBase = b.AllocReg(Math.Max(nvc, 1));
            b.AddOp2(Opcode.Integer, 0, vRowidReg);
            foreach (var row in rows)
            {
                for (int ci = 0; ci < nvc; ci++)
                {
                    if (ci < row.Count)
                        ExprCompiler.Compile(row[ci], vColBase + ci, ctx);
                    else
                        b.AddOp2(Opcode.Null, 0, vColBase + ci);
                }
                b.AddOp3(Opcode.MakeRecord, vColBase, nvc, vRecReg);
                b.AddOp2(Opcode.AddImm, vRowidReg, 1);
                b.AddOp3(Opcode.Insert, vCur, vRecReg, vRowidReg);
            }
        }

        var tvfJoinInfo = new Dictionary<int, (string funcName, List<Expr> args, int argReg)>();
        foreach (var (tvfCur, funcName, args, tvfAlias, _) in pendingTvfs)
        {
            b.AllocCursor(tvfCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, tvfCur, 0);

            int arg0Reg = ctx.AllocTemp(Math.Max(args.Count, 1));
            int tvfPos = cursorMap.FindIndex(c => c.cursor == tvfCur);
            if (tvfPos > 0)
            {
                tvfJoinInfo[tvfCur] = (funcName, args, arg0Reg);
            }
            else
            {
                for (int ai = 0; ai < args.Count; ai++)
                    ExprCompiler.Compile(args[ai], arg0Reg + ai, ctx);
                if (args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, arg0Reg);
                b.AddOp4Str(Opcode.TvfOpen, tvfCur, arg0Reg, args.Count, funcName);
            }
        }

        foreach (var (subCur, subSel) in pendingSubSelects)
        {
            string subSql = StatementSerializer.SelectToSql(subSel);
            b.AddOp4Str(Opcode.SubQueryEval, subCur, 0, 0, subSql);
        }

        var resultExprs = ExpandResultColumns(sel.Columns, ctx);
        int nCols = resultExprs.Count;


        ResolveOrderByAliases(sel.OrderBy, resultExprs);

        if (sel.WindowDefs != null && sel.WindowDefs.Count > 0)
        {
            var namedWindows = WindowDictionaryPool.Rent();
            foreach (var (wname, wspec) in sel.WindowDefs)
                namedWindows[wname] = wspec;
            foreach (var re in resultExprs)
                ResolveWindowNames(re.Expression, namedWindows);
            WindowDictionaryPool.Return(namedWindows);
        }

        bool isAgg = resultExprs.Exists(re => ContainsAggCall(re.Expression))
                  || (sel.GroupBy != null && sel.GroupBy.Count > 0);

        bool hasWindowFuncs = resultExprs.Exists(re => HasWindowFunc(re.Expression));
        if (hasWindowFuncs && !isAgg)
        {
            var overOrderBy = GetWindowOrderBy(resultExprs) ?? new List<OrderByItem>();
            int nWinOrderBy = overOrderBy.Count;
            var partitionBy = GetWindowPartitionBy(resultExprs) ?? new List<Expr>();
            int nPartitionBy = partitionBy.Count;
            int nSortKey = nPartitionBy + nWinOrderBy;

            var nonWinCols = new List<ResultColumn>(resultExprs.Count);
            foreach (var re in resultExprs)
                if (!HasWindowFunc(re.Expression)) nonWinCols.Add(re);
            int nNonWin = nonWinCols.Count;

            var lagLeadArgExprs = new List<Expr>(8);
            var lagLeadSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);

            var aggWinFuncs = new List<(Expr expr, string name, int argDataCol)>(8);
            var aggWinArgExprs = new List<Expr>(8);
            var aggWinArgCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            var winAggNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "SUM", "AVG", "COUNT", "MIN", "MAX", "TOTAL" };

            var tempWinExprs = new List<Expr>(8);
            bool needsTotalRowsFromExprs = false, needsCumeDist = false;

            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    var eName = e.Name;
                    if (eName != null)
                    {
                        if (eName.Equals("NTILE", StringComparison.OrdinalIgnoreCase) ||
                            eName.Equals("PERCENT_RANK", StringComparison.OrdinalIgnoreCase))
                            needsTotalRowsFromExprs = true;
                        if (eName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase))
                        { needsTotalRowsFromExprs = true; needsCumeDist = true; }
                    }

                    if (e.Over == null || !winAggNames.Contains(eName ?? "")) continue;
                    if (aggWinArgCols.ContainsKey(e)) continue;
                    Expr? argExpr = (e.Args?.Count >= 1
                        && !(string.Equals(eName, "COUNT", StringComparison.OrdinalIgnoreCase)
                             && e.Args[0].Kind == ExprKind.Star))
                        ? e.Args[0] : null;
                    int dataCol;
                    if (argExpr != null)
                    {
                        if (!aggWinArgCols.TryGetValue(argExpr, out dataCol))
                        {
                            dataCol = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                            aggWinArgCols[argExpr] = dataCol;
                            aggWinArgExprs.Add(argExpr);
                        }
                    }
                    else
                    {
                        dataCol = -1;
                    }
                    aggWinArgCols[e] = dataCol;
                    aggWinFuncs.Add((e, eName!, dataCol));
                }
            }

            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    if (e.Args?.Count >= 1 &&
                        (string.Equals(e.Name, "LAG", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(e.Name, "LEAD", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!lagLeadSorterCols.ContainsKey(e))
                        {
                            lagLeadSorterCols[e] = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                            lagLeadArgExprs.Add(e.Args[0]);
                        }
                    }
                }
            }
            int nStoredData = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;

            var firstLastNthArgExprs = new List<Expr>();
            var firstLastNthSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            var flnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE" };
            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    if (!flnNames.Contains(e.Name ?? "") || e.Args?.Count < 1) continue;
                    if (!firstLastNthSorterCols.ContainsKey(e))
                    {
                        int dataColFln = nStoredData + firstLastNthArgExprs.Count;
                        firstLastNthSorterCols[e] = dataColFln;
                        firstLastNthArgExprs.Add(e.Args[0]);
                    }
                }
            }
            nStoredData += firstLastNthArgExprs.Count;

            var outerOBStoredExprs = new List<Expr>();
            int outerOBStoredOffset = nStoredData;
            if ((sel.OrderBy?.Count ?? 0) > 0)
            {
                foreach (var ob in sel.OrderBy!)
                    outerOBStoredExprs.Add(ob.Expr);
                nStoredData += outerOBStoredExprs.Count;
            }


            bool needsTotalRows = needsTotalRowsFromExprs
                || aggWinFuncs.Any(f =>
                    f.expr.Over?.FrameEnd == WindowFrameBound.UnboundedFollowing ||
                    f.expr.Over?.FrameStart == WindowFrameBound.UnboundedFollowing ||
                    f.expr.Over?.FrameEnd == WindowFrameBound.Following ||
                    f.expr.Over?.FrameStart == WindowFrameBound.Following);

            int wSorterCur = cursorCount++;
            b.AllocCursor(wSorterCur + 1);
            var wDescFlags = new int[Math.Max(nSortKey, 1)];
            for (int k = 0; k < nWinOrderBy; k++)
                wDescFlags[nPartitionBy + k] = overOrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, wSorterCur, Math.Max(nSortKey, 1), 0,
                     new P4Union { Ai = wDescFlags },
                     P4Type.IntArray);

            int wSortBase = ctx.AllocTemp(Math.Max(nSortKey, 1) + Math.Max(nStoredData, 1));
            var wLoopTops = new List<int>();

            var wJoinOnConds = new Expr?[cursorMap.Count];
            for (int i = 1; i < cursorMap.Count; i++)
            {
                var fi = sel.From.Count > i ? sel.From[i] : null;
                if (fi != null) wJoinOnConds[i] = BuildJoinCondExpr(fi);
            }

            for (int i = 0; i < cursorMap.Count; i++)
            {
                var (wcur, wendLabel) = cursorMap[i];
                b.AddOp2(Opcode.Rewind, wcur, wendLabel);
                wLoopTops.Add(b.Vdbe.NOp);
            }

            int wSkipLabel = b.MakeLabel();

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (wJoinOnConds[i] == null) continue;
                int condR = ctx.AllocTemp();
                ExprCompiler.Compile(wJoinOnConds[i]!, condR, ctx);
                b.AddOp2(Opcode.IfNot, condR, wSkipLabel);
            }
            if (sel.Where != null)
            {
                int wCondReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, wCondReg, ctx);
                b.AddOp2(Opcode.IfNot, wCondReg, wSkipLabel);
            }

            for (int k = 0; k < nPartitionBy; k++)
                ExprCompiler.Compile(partitionBy[k], wSortBase + k, ctx);
            for (int k = 0; k < nWinOrderBy; k++)
                ExprCompiler.Compile(overOrderBy[k].Expr, wSortBase + nPartitionBy + k, ctx);

            for (int k = 0; k < nNonWin; k++)
                ExprCompiler.Compile(nonWinCols[k].Expression!, wSortBase + nSortKey + k, ctx);

            for (int k = 0; k < aggWinArgExprs.Count; k++)
                ExprCompiler.Compile(aggWinArgExprs[k], wSortBase + nSortKey + nNonWin + k, ctx);

            for (int k = 0; k < lagLeadArgExprs.Count; k++)
                ExprCompiler.Compile(lagLeadArgExprs[k], wSortBase + nSortKey + nNonWin + aggWinArgExprs.Count + k, ctx);

            int flnBaseOff = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;
            for (int k = 0; k < firstLastNthArgExprs.Count; k++)
                ExprCompiler.Compile(firstLastNthArgExprs[k], wSortBase + nSortKey + flnBaseOff + k, ctx);
            for (int k = 0; k < outerOBStoredExprs.Count; k++)
                ExprCompiler.Compile(outerOBStoredExprs[k], wSortBase + nSortKey + outerOBStoredOffset + k, ctx);
            b.AddOp3(Opcode.SorterInsert, wSorterCur, wSortBase, Math.Max(nSortKey, 1) + nStoredData);

            b.ResolveLabel(wSkipLabel);
            for (int i = cursorMap.Count - 1; i >= 0; i--)
            {
                var (wcur, wendLabel) = cursorMap[i];
                b.AddOp2(Opcode.Next, wcur, wLoopTops[i]);
                b.ResolveLabel(wendLabel);
            }

            b.AddOp1(Opcode.SorterSort, wSorterCur);

            var windowAggRegs = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            foreach (var (aggExpr, aggFn, _) in aggWinFuncs)
            {
                string fn = aggFn.ToUpperInvariant();
                if (fn == "AVG")
                {
                    int sumR = ctx.AllocTemp();
                    int cntR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, sumR);
                    b.AddOp2(Opcode.Integer, 0, cntR);
                    windowAggRegs[aggExpr] = sumR;
                }
                else if (fn == "COUNT")
                {
                    int cntR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, cntR);
                    windowAggRegs[aggExpr] = cntR;
                }
                else if (fn is "MIN" or "MAX")
                {
                    int minMaxR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, minMaxR);
                    windowAggRegs[aggExpr] = minMaxR;
                }
                else
                {
                    int sumR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, sumR);
                    windowAggRegs[aggExpr] = sumR;
                }
            }
            ctx.WindowAggRegs = windowAggRegs.Count > 0 ? windowAggRegs : null;

            int wCounterReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wCounterReg);
            ctx.WindowCounterReg = wCounterReg;

            int wRowIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, -1, wRowIdxReg);

            int wAbsRowIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, -1, wAbsRowIdxReg);

            int wPartStartReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wPartStartReg);

            int wRankReg = ctx.AllocTemp();
            int wDenseRankReg = ctx.AllocTemp();
            int isFirstRowReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 1, wRankReg);
            b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
            b.AddOp2(Opcode.Integer, 1, isFirstRowReg);
            ctx.WindowRankReg = wRankReg;
            ctx.WindowDenseRankReg = wDenseRankReg;

            int curKeyBase = -1;
            int prevKeyBase = -1;
            if (nSortKey > 0)
            {
                curKeyBase = ctx.AllocTemp(nSortKey);
                prevKeyBase = ctx.AllocTemp(nSortKey);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.Null, 0, prevKeyBase + k);
                ctx.WindowPrevKeyBase = prevKeyBase;
                ctx.WindowCurKeyBase = curKeyBase;
                ctx.WindowNOrderBy = nSortKey;
            }

            ctx.WindowSorterCur = wSorterCur;
            ctx.WindowPartStartReg = wPartStartReg;
            ctx.WindowLagLeadSorterCols = lagLeadSorterCols;
            ctx.WindowFirstLastNthSorterCols = firstLastNthSorterCols.Count > 0
                                                ? firstLastNthSorterCols : null;

            int wTotalRowsReg = -1;
            if (needsTotalRows)
            {
                wTotalRowsReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, wTotalRowsReg);
                int preScanEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, wSorterCur, preScanEndLabel);
                int preScanTop = b.Vdbe.NOp;
                b.AddOp2(Opcode.AddImm, wTotalRowsReg, 1);
                b.AddOp2(Opcode.SorterNext, wSorterCur, preScanTop);
                b.ResolveLabel(preScanEndLabel);
                ctx.WindowTotalRowsReg = wTotalRowsReg;
            }

            bool needsPerPartitionTotal = needsTotalRows && nPartitionBy > 0;
            int wPartTotalRowsReg = -1;
            if (needsPerPartitionTotal)
            {
                wPartTotalRowsReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 1, wPartTotalRowsReg);
                ctx.WindowTotalRowsReg = wPartTotalRowsReg;
            }

            int wCumeDistNumReg = -1;
            if (needsCumeDist)
            {
                wCumeDistNumReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 1, wCumeDistNumReg);
                ctx.WindowCumeDistNumReg = wCumeDistNumReg;
            }

            bool needsPartEnd = nPartitionBy > 0 && wTotalRowsReg >= 0 && aggWinFuncs.Any(f =>
                f.expr.Over?.FrameEnd == WindowFrameBound.UnboundedFollowing ||
                ((f.expr.Over?.FrameType ?? WindowFrameType.Rows) == WindowFrameType.Range &&
                 (f.expr.Over?.FrameEnd == WindowFrameBound.Following ||
                  f.expr.Over?.FrameEnd == WindowFrameBound.CurrentRow ||
                  f.expr.Over?.FrameStart == WindowFrameBound.Preceding ||
                  f.expr.Over?.FrameStart == WindowFrameBound.Following)));
            int wPartEndReg = -1;
            if (needsPartEnd)
            {
                wPartEndReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, wPartEndReg);
            }

            bool hasRangeFrames = aggWinFuncs.Any(f => !IsDefaultFrame(f.expr.Over) &&
                (f.expr.Over?.FrameType ?? WindowFrameType.Rows) == WindowFrameType.Range);
            int orderBySorterKeyIdx = nPartitionBy;

            int wSortEndLabel = b.MakeLabel();


            bool hasOuterOrderBy = (sel.OrderBy?.Count ?? 0) > 0;
            int outerSortCur = -1;
            int outerSortBase = -1;
            int nOuterOB = sel.OrderBy?.Count ?? 0;
            if (hasOuterOrderBy)
            {
                outerSortCur = cursorCount++;
                b.AllocCursor(outerSortCur + 1);
                var outerDescFlags = new int[nOuterOB];
                var outerCollFlags = new string?[nOuterOB];
                for (int k = 0; k < nOuterOB; k++)
                {
                    outerDescFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
                    outerCollFlags[k] = ExprCompiler.GetOrderByCollation(sel.OrderBy[k].Expr, ctx);
                }
                b.AddOp4(Opcode.SorterOpen, outerSortCur, nOuterOB, 0,
                         new P4Union { Ai = outerDescFlags, P = outerCollFlags }, P4Type.IntArray);
                outerSortBase = ctx.AllocTemp(nOuterOB + nCols);
            }

            b.AddOp2(Opcode.Rewind, wSorterCur, wSortEndLabel);
            int wSortLoopTop = b.Vdbe.NOp;

            b.AddOp2(Opcode.AddImm, wCounterReg, 1);
            b.AddOp2(Opcode.AddImm, wRowIdxReg, 1);
            b.AddOp2(Opcode.AddImm, wAbsRowIdxReg, 1);

            if (nSortKey > 0)
            {
                b.AddOp3(Opcode.SorterKeys, wSorterCur, curKeyBase, nSortKey);

                int firstRowLabel = b.MakeLabel();
                int partChangedLabel = b.MakeLabel();
                int orderChangedLabel = b.MakeLabel();
                int notChangedLabel = b.MakeLabel();

                b.AddOp2(Opcode.If, isFirstRowReg, firstRowLabel);


                if (nPartitionBy > 0)
                {
                    for (int k = 0; k < nPartitionBy; k++)
                        b.AddOp3(Opcode.Ne, prevKeyBase + k, partChangedLabel, curKeyBase + k);
                }

                if (nWinOrderBy > 0)
                {
                    for (int k = 0; k < nWinOrderBy; k++)
                        b.AddOp3(Opcode.Ne, prevKeyBase + nPartitionBy + k, orderChangedLabel, curKeyBase + nPartitionBy + k);
                }
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(orderChangedLabel);
                b.AddOp2(Opcode.SCopy, wCounterReg, wRankReg);
                b.AddOp2(Opcode.AddImm, wDenseRankReg, 1);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(partChangedLabel);
                b.AddOp2(Opcode.Integer, 1, wCounterReg);
                b.AddOp2(Opcode.Integer, 1, wRankReg);
                b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
                b.AddOp2(Opcode.Integer, 0, wRowIdxReg);
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, wPartStartReg);

                foreach (var (wAggExpr, wAggFn, _) in aggWinFuncs)
                {
                    if (!IsDefaultFrame(wAggExpr.Over)) continue;
                    int runReg = windowAggRegs[wAggExpr];
                    string wFn = wAggFn.ToUpperInvariant();
                    if (wFn is "COUNT" or "SUM" or "TOTAL")
                        b.AddOp2(Opcode.Integer, 0, runReg);
                    else if (wFn == "AVG")
                    { b.AddOp2(Opcode.Integer, 0, runReg); b.AddOp2(Opcode.Integer, 0, runReg + 1); }
                    else if (wFn is "MIN" or "MAX")
                        b.AddOp2(Opcode.Null, 0, runReg);
                }
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (needsPartEnd)
                    EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
                if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                    EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                        curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(firstRowLabel);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                b.AddOp2(Opcode.Integer, 0, isFirstRowReg);
                if (needsPartEnd)
                    EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
                if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                    EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                        curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);

                b.ResolveLabel(notChangedLabel);
            }

            if (windowAggRegs.Count > 0)
            {

                int nAggArgCols = aggWinArgExprs.Count;
                int aggArgBase = nAggArgCols > 0 ? ctx.AllocTemp(nAggArgCols) : -1;
                if (nAggArgCols > 0)
                {

                    int fullDataCount = nNonWin + nAggArgCols;
                    int fullDataBase = ctx.AllocTemp(Math.Max(fullDataCount, 1));
                    if (fullDataCount > 0)
                        b.AddOp3(Opcode.SorterData, wSorterCur, fullDataBase, fullDataCount);
                    for (int k = 0; k < nAggArgCols; k++)
                        b.AddOp2(Opcode.SCopy, fullDataBase + nNonWin + k, aggArgBase + k);
                }

                foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
                {

                    if (!IsDefaultFrame(aggExpr.Over)) continue;

                    string fn = aggFn.ToUpperInvariant();
                    int runReg = windowAggRegs[aggExpr];

                    if (fn == "COUNT")
                    {
                        b.AddOp2(Opcode.AddImm, runReg, 1);
                    }
                    else if (fn == "AVG")
                    {

                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp3(Opcode.Add, runReg, argReg, runReg);
                            b.AddOp2(Opcode.AddImm, runReg + 1, 1);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn is "SUM" or "TOTAL")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp3(Opcode.Add, runReg, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn == "MIN")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);

                            int alreadySetL = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.AddOp2(Opcode.Goto, 0, skipNullL);
                            b.ResolveLabel(alreadySetL);

                            b.AddOp3(Opcode.Ge, argReg, skipNullL, runReg);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn == "MAX")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            int alreadySetL = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.AddOp2(Opcode.Goto, 0, skipNullL);
                            b.ResolveLabel(alreadySetL);

                            b.AddOp3(Opcode.Le, argReg, skipNullL, runReg);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                }
            }

            foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
            {
                if (IsDefaultFrame(aggExpr.Over)) continue;
                var spec = aggExpr.Over!;
                EmitFrameWindowAgg(
                    wSorterCur, wAbsRowIdxReg, wPartStartReg, wTotalRowsReg, wPartEndReg,
                    aggFn, argDataCol,
                    spec.FrameStartOffset, spec.FrameEndOffset,
                    spec.FrameStart, spec.FrameEnd,
                    spec.FrameType, orderBySorterKeyIdx,
                    windowAggRegs[aggExpr],
                    ctx, b);
            }



            int nAllStoredData = nStoredData;
            int wDataBase = ctx.AllocTemp(Math.Max(nAllStoredData, 1));
            if (nAllStoredData > 0)
                b.AddOp3(Opcode.SorterData, wSorterCur, wDataBase, nAllStoredData);


            var winResultMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int k = 0; k < nNonWin; k++)
            {
                string key = StatementSerializer.ExprToSql(nonWinCols[k].Expression);
                winResultMap[key] = wDataBase + k;
            }

            for (int k = 0; k < aggWinArgExprs.Count; k++)
            {
                string key = StatementSerializer.ExprToSql(aggWinArgExprs[k]);
                winResultMap[key] = wDataBase + nNonWin + k;
            }

            for (int k = 0; k < lagLeadArgExprs.Count; k++)
            {
                string key = StatementSerializer.ExprToSql(lagLeadArgExprs[k]);
                winResultMap[key] = wDataBase + nNonWin + aggWinArgExprs.Count + k;
            }

            int wResultBase = ctx.AllocTemp(nCols);

            ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;

            int nonWinIdx = 0;
            for (int i = 0; i < nCols; i++)
            {
                if (HasWindowFunc(resultExprs[i].Expression))
                    ExprCompiler.Compile(resultExprs[i].Expression!, wResultBase + i, ctx);
                else
                {
                    b.AddOp2(Opcode.SCopy, wDataBase + nonWinIdx, wResultBase + i);
                    nonWinIdx++;
                }
            }


            for (int k = 0; k < nCols; k++)
            {
                if (resultExprs[k].Alias != null)
                    winResultMap[resultExprs[k].Alias!] = wResultBase + k;
                string eKey = StatementSerializer.ExprToSql(resultExprs[k].Expression);
                winResultMap[eKey] = wResultBase + k;
            }
            ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;

            if (hasOuterOrderBy)
            {
                for (int k = 0; k < nOuterOB; k++)
                    b.AddOp2(Opcode.SCopy, wDataBase + outerOBStoredOffset + k, outerSortBase + k);
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, wResultBase + k, outerSortBase + nOuterOB + k);
                b.AddOp3(Opcode.SorterInsert, outerSortCur, outerSortBase, nOuterOB + nCols);
            }
            else
            {
                b.AddOp2(Opcode.ResultRow, wResultBase, nCols);
            }
            ctx.HavingResultMap = null;

            b.AddOp2(Opcode.SorterNext, wSorterCur, wSortLoopTop);
            b.ResolveLabel(wSortEndLabel);

            if (hasOuterOrderBy)
            {
                int outerDrainBase = ctx.AllocTemp(nCols);
                b.AddOp1(Opcode.SorterSort, outerSortCur);
                int outerDrainEnd = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, outerSortCur, outerDrainEnd);
                int outerDrainTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.SorterData, outerSortCur, outerDrainBase, nCols);
                b.AddOp2(Opcode.ResultRow, outerDrainBase, nCols);
                b.AddOp2(Opcode.SorterNext, outerSortCur, outerDrainTop);
                b.ResolveLabel(outerDrainEnd);
            }

            b.AddOp0(Opcode.Halt);
            b.SetNumCols(nCols);
            for (int i = 0; i < nCols; i++)
            {
                string colName = resultExprs[i].Alias
                    ?? ExprToName(resultExprs[i].Expression)
                    ?? $"col{i}";
                b.SetColName(i, 0, colName);
            }
            return;
        }

        if (!isAgg)
        {

            int nOrderBy = sel.OrderBy?.Count ?? 0;
            bool hasOrderBy = nOrderBy > 0;

            int limitReg = -1;
            int offsetReg = -1;
            if (sel.Limit != null)
            {
                limitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            }
            if (sel.Offset != null)
            {
                offsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, offsetReg, ctx);
            }

            int limitZeroLabel = -1;
            if (limitReg >= 0)
            {
                limitZeroLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
            }

            IndexInfo? matchingCompositeIndex = null;
            bool canSkipSorter = false; 
            if (hasOrderBy && sel.Where == null && cursorMap.Count == 1 && ctx.Tables.Count >= 1 && 
                (sel.GroupBy == null || sel.GroupBy.Count == 0))
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];
                
                List<string> orderByColumns = new();
                List<bool> orderByDesc = new();
                bool allColumnsSimple = true;
                
                foreach (var obItem in sel.OrderBy!)
                {
                    if (obItem.Expr.Kind == ExprKind.Column && obItem.Expr.Name != null)
                    {
                        orderByColumns.Add(obItem.Expr.Name);
                        orderByDesc.Add(obItem.Desc);
                    }
                    else
                    {
                        allColumnsSimple = false;
                        break;
                    }
                }
                
                // Check for presorted input: ORDER BY rowid ASC (natural B-tree order)
                if (allColumnsSimple && orderByColumns.Count == 1 && 
                    orderByColumns[0] == "rowid" && !orderByDesc[0])
                {
                    canSkipSorter = true;
                }
                
                if (allColumnsSimple && orderByColumns.Count > 0 && !canSkipSorter)
                {
                    var tableIndexes = schema.IndexesForTable(tInfo.Name);
                    foreach (var idx in tableIndexes)
                    {
                        if (idx.Columns.Count >= orderByColumns.Count &&
                            idx.Descending.Count >= orderByColumns.Count)
                        {
                            bool matches = true;
                            for (int i = 0; i < orderByColumns.Count; i++)
                            {
                                if (idx.Columns[i] != orderByColumns[i] ||
                                    idx.Descending[i] != orderByDesc[i])
                                {
                                    matches = false;
                                    break;
                                }
                            }
                            
                            if (matches)
                            {
                                matchingCompositeIndex = idx;
                                break;
                            }
                        }
                    }
                }
            }

            int sorterCursor = -1;
            int sortBase = -1;
            int indexCursorForOrder = -1;
            if (hasOrderBy && !canSkipSorter)  
            {
                if (matchingCompositeIndex == null)
                {
                    sorterCursor = cursorCount++;
                    b.AllocCursor(sorterCursor + 1);
                    sortBase = ctx.AllocTemp(nOrderBy + nCols);

                    var descFlags = new int[nOrderBy];
                    for (int k = 0; k < nOrderBy; k++)
                        descFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
                    var collFlags = new string?[nOrderBy];
                    for (int k = 0; k < nOrderBy; k++)
                        collFlags[k] = ExprCompiler.GetOrderByCollation(sel.OrderBy![k].Expr, ctx);
                    
                    if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 } && sel.Offset == null)
                    {
                        var sortMeta = new SortMetadata
                        {
                            SorterCursor = sorterCursor,
                            UseExternalSort = true,
                            Limit = (int)sel.Limit.IntVal,
                            SortColumnCount = nOrderBy,
                            SortDescending = descFlags.Length > 0 && descFlags[0] == 1
                        };
                        b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                        b.Vdbe.SortMetadata[sorterCursor] = sortMeta;
                    }
                    
                    b.AddOp4(Opcode.SorterOpen, sorterCursor, nOrderBy, 0,
                             new P4Union { Ai = descFlags, P = collFlags }, P4Type.IntArray);
                }
                else
                {
                    indexCursorForOrder = cursorCount++;
                    b.AllocCursor(indexCursorForOrder + 1);
                }
            }

            if (cursorMap.Count == 1 && ctx.Tables.Count >= 1)
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];
                var terms = CollectWhereTerms(sel.Where);
                var qplan = SelectQueryPlan(terms, tAlias, tInfo, schema);

                if (qplan.Type == QueryPlan.PlanType.RowidEquality)
                {

                    int rowidReg3 = ctx.AllocTemp();
                    ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, rowidReg3, ctx);
                    int exitLbl2 = b.MakeLabel();
                    b.AddOp3(Opcode.NotExists, tCursor, exitLbl2, rowidReg3);

                    int skipLbl2 = -1;
                    if (qplan.RemainingTerms.Count > 0 && sel.Where != null)
                    {
                        int condReg3 = ctx.AllocTemp();
                        ExprCompiler.Compile(sel.Where, condReg3, ctx);
                        skipLbl2 = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, condReg3, skipLbl2);
                    }
                    if (offsetReg >= 0)
                    {
                        int dontSkipL = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                        b.AddOp2(Opcode.AddImm, offsetReg, -1);
                        if (skipLbl2 < 0) skipLbl2 = b.MakeLabel();
                        b.AddOp2(Opcode.Goto, 0, skipLbl2);
                        b.ResolveLabel(dontSkipL);
                    }
                    int baseReg3 = ctx.AllocTemp(Math.Max(nCols, 1));
                    for (int i = 0; i < nCols; i++)
                        ExprCompiler.Compile(resultExprs[i].Expression!, baseReg3 + i, ctx);
                    b.AddOp2(Opcode.ResultRow, baseReg3, nCols);
                    if (skipLbl2 != -1) b.ResolveLabel(skipLbl2);
                    b.ResolveLabel(exitLbl2);
                    if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn3 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn3);
                    }
                    return;
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexEquality ||
                         qplan.Type == QueryPlan.PlanType.IndexRange)
                {

                    var idxInfo3 = schema.FindIndex(qplan.IndexName!);
                    if (idxInfo3 != null)
                    {
                        int idxCsr3 = cursorCount++;
                        b.AllocCursor(idxCsr3 + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxCsr3, 0, 0, qplan.IndexName!);

                        int nIdxKeyCols = 1;
                        int keyReg3 = ctx.AllocTemp(nIdxKeyCols);
                        int idxExitL = b.MakeLabel();

                        if (qplan.Type == QueryPlan.PlanType.IndexEquality)
                        {
                            ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, keyReg3, ctx);
                            b.AddOp4Int(Opcode.SeekGE, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                        }
                        else
                        {

                            if (qplan.LowerBound != null)
                            {
                                ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg3, ctx);
                                var seekOp = qplan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                                b.AddOp4Int(seekOp, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                            }
                            else
                            {

                                b.AddOp2(Opcode.Rewind, idxCsr3, idxExitL);
                            }
                        }

                        int idxLoopTop = b.Vdbe.NOp;

                        int ubKeyReg = -1;
                        if (qplan.Type == QueryPlan.PlanType.IndexEquality)
                        {

                            b.AddOp4Int(Opcode.IdxGT, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                        }
                        else if (qplan.UpperBound != null)
                        {
                            ubKeyReg = ctx.AllocTemp(nIdxKeyCols);
                            ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, ubKeyReg, ctx);
                            var stopOp = qplan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                            b.AddOp4Int(stopOp, idxCsr3, idxExitL, ubKeyReg, nIdxKeyCols);
                        }

                        int idxRowidReg = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, idxCsr3, idxRowidReg);
                        int idxSkipL = b.MakeLabel();
                        b.AddOp3(Opcode.NotExists, tCursor, idxSkipL, idxRowidReg);

                        int skipLbl3 = -1;
                        if (sel.Where != null)
                        {
                            int condReg4 = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, condReg4, ctx);
                            skipLbl3 = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, condReg4, skipLbl3);
                        }

                        if (offsetReg >= 0)
                        {
                            int dontSkipL2 = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL2);
                            b.AddOp2(Opcode.AddImm, offsetReg, -1);
                            if (skipLbl3 < 0) skipLbl3 = b.MakeLabel();
                            b.AddOp2(Opcode.Goto, 0, skipLbl3);
                            b.ResolveLabel(dontSkipL2);
                        }

                        if (!hasOrderBy)
                        {

                            int baseReg4 = ctx.AllocTemp(Math.Max(nCols, 1));
                            for (int i = 0; i < nCols; i++)
                                ExprCompiler.Compile(resultExprs[i].Expression!, baseReg4 + i, ctx);
                            b.AddOp2(Opcode.ResultRow, baseReg4, nCols);

                            if (limitReg >= 0)
                            {
                                int limitHitLabel2 = b.MakeLabel();
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel2);
                                if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                                b.ResolveLabel(idxSkipL);
                                b.AddOp2(Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                                b.ResolveLabel(limitHitLabel2);
                            }
                            else
                            {
                                if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                                b.ResolveLabel(idxSkipL);
                                b.AddOp2(Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                            }

                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }
                        else
                        {

                            for (int k = 0; k < nOrderBy; k++)
                                ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                            b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);

                            if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                            b.ResolveLabel(idxSkipL);
                            b.AddOp2(Opcode.Next, idxCsr3, idxLoopTop);
                            b.ResolveLabel(idxExitL);

                            b.AddOp1(Opcode.SorterSort, sorterCursor);
                            int drainEndL4 = b.MakeLabel();
                            int drainBase4 = ctx.AllocTemp(Math.Max(nCols, 1));
                            b.AddOp2(Opcode.Rewind, sorterCursor, drainEndL4);
                            int drainLoopTop4 = b.Vdbe.NOp;

                            if (offsetReg >= 0)
                            {
                                int dontSkipD4 = b.MakeLabel();
                                int skipDrainD4 = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipD4);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, skipDrainD4);
                                b.ResolveLabel(dontSkipD4);
                                b.AddOp3(Opcode.SorterData, sorterCursor, drainBase4, nCols);
                                b.AddOp2(Opcode.ResultRow, drainBase4, nCols);
                                if (limitReg >= 0)
                                {
                                    int limHitD4 = b.MakeLabel();
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHitD4);
                                    b.ResolveLabel(skipDrainD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                    b.ResolveLabel(limHitD4);
                                }
                                else
                                {
                                    b.ResolveLabel(skipDrainD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                }
                            }
                            else
                            {
                                b.AddOp3(Opcode.SorterData, sorterCursor, drainBase4, nCols);
                                b.AddOp2(Opcode.ResultRow, drainBase4, nCols);
                                if (limitReg >= 0)
                                {
                                    int limHitD4 = b.MakeLabel();
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHitD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                    b.ResolveLabel(limHitD4);
                                }
                                else
                                {
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                }
                            }
                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }
                    }
                }
            }

            var joinOnConds = new Expr?[cursorMap.Count];
            var matchedRegs = new int[cursorMap.Count];
            var rowidProbeExpr = new Expr?[cursorMap.Count];
            var indexProbe = new IndexJoinProbe?[cursorMap.Count];
            var idxProbeCursor = new int[cursorMap.Count];
            var idxProbeKeyReg = new int[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) { matchedRegs[i] = -1; idxProbeCursor[i] = -1; idxProbeKeyReg[i] = -1; }
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                var fi = sel.From[i];
                joinOnConds[i] = BuildJoinCondExpr(fi);
                if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                    matchedRegs[i] = ctx.AllocTemp();
            }

            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                TableInfo? innerTi = null;
                int innerCur = cursorMap[i].cursor;
                foreach (var (_, t, c) in ctx.Tables) if (c == innerCur) { innerTi = t; break; }
                if (matchedRegs[i] < 0)
                    rowidProbeExpr[i] = TryGetRowidJoinProbe(joinOnConds[i], innerCur, innerTi, ctx);
                if (rowidProbeExpr[i] == null)
                    indexProbe[i] = TryGetIndexJoinProbe(joinOnConds[i], innerCur, innerTi, ctx, schema);
            }

            int baseReg = hasOrderBy ? -1 : ctx.AllocTemp(Math.Max(nCols, 1));

            int distinctSetReg = -1;
            int distinctKeyReg = -1;
            if (sel.Distinct && !hasOrderBy)
            {
                distinctSetReg = ctx.AllocTemp();
                distinctKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, distinctSetReg);
            }

            var loopTops = new List<int>();
            if (cursorMap.Count > 0)
            {
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (indexProbe[i] != null)
                    {
                        idxProbeCursor[i] = cursorCount++;
                        b.AllocCursor(idxProbeCursor[i] + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxProbeCursor[i], 0, 0, indexProbe[i]!.Value.IndexName);
                        idxProbeKeyReg[i] = ctx.AllocTemp();
                    }
                }

                EmitRTreeFilterIfNeeded(cursorMap[0].cursor, rTreeCursors, sel.Where, ctx, b);
                b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                loopTops.Add(b.Vdbe.NOp);
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 0, matchedRegs[i]);
                    if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJ))
                    {
                        for (int ai = 0; ai < tvfJ.args.Count; ai++)
                            ExprCompiler.Compile(tvfJ.args[ai], tvfJ.argReg + ai, ctx);
                        if (tvfJ.args.Count == 0)
                            b.AddOp2(Opcode.Null, 0, tvfJ.argReg);
                        b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJ.argReg, tvfJ.args.Count, tvfJ.funcName);
                    }
                    EmitRTreeFilterIfNeeded(cursorMap[i].cursor, rTreeCursors, sel.Where, ctx, b);
                    if (rowidProbeExpr[i] != null)
                    {
                        loopTops.Add(-1);
                    }
                    else if (indexProbe[i] != null)
                    {
                        ExprCompiler.Compile(indexProbe[i]!.Value.OuterKeyExpr, idxProbeKeyReg[i], ctx);
                        if (matchedRegs[i] >= 0)
                            b.AddOp2(Opcode.IsNull, idxProbeKeyReg[i], cursorMap[i].endLabel);
                        b.AddOp4Int(Opcode.SeekGE, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], 1);
                        loopTops.Add(b.Vdbe.NOp);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                        loopTops.Add(b.Vdbe.NOp);
                    }
                }
            }

            int skipLabel = b.MakeLabel();

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (joinOnConds[i] == null)
                {
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                if (rowidProbeExpr[i] != null)
                {
                    int rowidR = ctx.AllocTemp();
                    ExprCompiler.Compile(rowidProbeExpr[i]!, rowidR, ctx);
                    b.AddOp2(Opcode.MustBeInt, rowidR, skipLabel);
                    b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR);
                    continue;
                }
                if (indexProbe[i] != null)
                {
                    b.AddOp4Int(Opcode.IdxGT, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], 1);
                    int rowidR2 = ctx.AllocTemp();
                    b.AddOp2(Opcode.IdxRowid, idxProbeCursor[i], rowidR2);
                    b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR2);
                    if (indexProbe[i]!.Value.Residual != null)
                    {
                        int condRr = ctx.AllocTemp();
                        ExprCompiler.Compile(indexProbe[i]!.Value.Residual!, condRr, ctx);
                        b.AddOp2(Opcode.IfNot, condRr, skipLabel);
                    }
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                int condR = ctx.AllocTemp();
                ExprCompiler.Compile(joinOnConds[i]!, condR, ctx);
                b.AddOp2(Opcode.IfNot, condR, skipLabel);
                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
            }

            if (sel.Where != null)
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            }

            if (hasOrderBy && !canSkipSorter)
            {
                if (matchingCompositeIndex != null)
                {

                }
                else
                {
                    for (int k = 0; k < nOrderBy; k++)
                        ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);

                    for (int k = 0; k < nCols; k++)
                        ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);

                    b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                }
            }
            else if (canSkipSorter)
            {
                int directBaseReg = ctx.AllocTemp(Math.Max(nCols, 1));
                if (offsetReg >= 0)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                for (int i = 0; i < nCols; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, directBaseReg + i, ctx);

                if (sel.Distinct)
                {
                    b.AddOp3(Opcode.MakeRecord, directBaseReg, nCols, distinctKeyReg);
                    b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, distinctKeyReg);
                    b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, directBaseReg, nCols);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] < 0)
                    {
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    int nextCursor1 = (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursor1, loopTops[i]);
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegs[i] >= 0)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        if (offsetReg >= 0)
                        {
                            int dontSkipNull = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                            b.AddOp2(Opcode.AddImm, offsetReg, -1);
                            b.AddOp2(Opcode.Goto, 0, afterNullL);
                            b.ResolveLabel(dontSkipNull);
                        }
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, directBaseReg + k, ctx);
                        b.AddOp2(Opcode.ResultRow, directBaseReg, nCols);
                        if (limitReg >= 0)
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                        b.ResolveLabel(afterNullL);
                    }
                }

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(nCols);
                for (int i = 0; i < nCols; i++)
                {
                    string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                    b.SetColName(i, 0, cn);
                }
                return;
            }
            else
            {

                if (offsetReg >= 0)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                for (int i = 0; i < nCols; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, baseReg + i, ctx);

                if (sel.Distinct)
                {
                    b.AddOp3(Opcode.MakeRecord, baseReg, nCols, distinctKeyReg);
                    b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, distinctKeyReg);
                    b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] < 0)
                    {
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    int nextCursor1 = (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursor1, loopTops[i]);
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegs[i] >= 0)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        if (offsetReg >= 0)
                        {
                            int dontSkipNull = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                            b.AddOp2(Opcode.AddImm, offsetReg, -1);
                            b.AddOp2(Opcode.Goto, 0, afterNullL);
                            b.ResolveLabel(dontSkipNull);
                        }
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                        b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                        if (limitReg >= 0)
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                        b.ResolveLabel(afterNullL);
                    }
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    var fi2 = sel.From[i];
                    if ((fi2.Join & JoinType.Full) == 0) continue;

                    int leftCursor = cursorMap[i - 1].cursor;
                    int rightCursor = cursorMap[i].cursor;

                    int fojEnd = b.MakeLabel();
                    int fojNext = b.MakeLabel();
                    int fojTopLbl = b.MakeLabel();
                    int fojAEnd = b.MakeLabel();
                    int fojATop = b.MakeLabel();
                    int fojFound = ctx.AllocTemp();
                    int fojSkip = b.MakeLabel();

                    b.AddOp2(Opcode.Rewind, rightCursor, fojEnd);
                    b.ResolveLabel(fojTopLbl);

                    b.AddOp2(Opcode.Integer, 0, fojFound);
                    b.AddOp2(Opcode.Rewind, leftCursor, fojAEnd);
                    b.ResolveLabel(fojATop);
                    if (joinOnConds[i] != null)
                    {
                        int onR = ctx.AllocTemp();
                        ExprCompiler.Compile(joinOnConds[i]!, onR, ctx);
                        int skipAMatch = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, onR, skipAMatch);
                        b.AddOp2(Opcode.Integer, 1, fojFound);
                        b.AddOp2(Opcode.Goto, 0, fojAEnd);
                        b.ResolveLabel(skipAMatch);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Integer, 1, fojFound);
                        b.AddOp2(Opcode.Goto, 0, fojAEnd);
                    }
                    b.AddOp2(Opcode.Next, leftCursor, fojATop);
                    b.ResolveLabel(fojAEnd);

                    b.AddOp2(Opcode.If, fojFound, fojSkip);

                    b.AddOp2(Opcode.NullRow, leftCursor, 0);
                    for (int k = 0; k < nCols; k++)
                        ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                    b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                    if (limitReg >= 0)
                        b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);

                    b.ResolveLabel(fojSkip);
                    b.AddOp2(Opcode.Next, rightCursor, fojTopLbl);
                    b.ResolveLabel(fojEnd);
                }

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(nCols);
                for (int i = 0; i < nCols; i++)
                {
                    string cn = resultExprs[i].Alias
                        ?? ExprToName(resultExprs[i].Expression)
                        ?? $"col{i}";
                    b.SetColName(i, 0, cn);
                }
                return;
            }

            b.ResolveLabel(skipLabel);
            for (int i = cursorMap.Count - 1; i >= 0; i--)
            {
                var (cursor, endLabel) = cursorMap[i];
                if (i > 0 && loopTops[i] < 0)
                {
                    b.ResolveLabel(endLabel);
                    continue;
                }
                int nextCursor2 = (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                b.AddOp2(Opcode.Next, nextCursor2, loopTops[i]);
                b.ResolveLabel(endLabel);

                if (i > 0 && matchedRegs[i] >= 0)
                {
                    int afterNullL = b.MakeLabel();
                    b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                    b.AddOp2(Opcode.NullRow, cursor, 0);
                    if (sel.Where != null)
                    {
                        int nullCondR = ctx.AllocTemp();
                        ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                        b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                    }
                    for (int k = 0; k < nOrderBy; k++)
                        ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                    for (int k = 0; k < nCols; k++)
                        ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                    b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                    b.ResolveLabel(afterNullL);
                }
            }


            for (int i = 1; i < cursorMap.Count; i++)
            {
                var fi2 = sel.From[i];
                if ((fi2.Join & JoinType.Full) == 0) continue;

                int leftCursor2 = cursorMap[i - 1].cursor;
                int rightCursor2 = cursorMap[i].cursor;

                int fojEnd2 = b.MakeLabel();
                int fojTopLbl2 = b.MakeLabel();
                int fojAEnd2 = b.MakeLabel();
                int fojATop2 = b.MakeLabel();
                int fojFound2 = ctx.AllocTemp();
                int fojSkip2 = b.MakeLabel();

                b.AddOp2(Opcode.Rewind, rightCursor2, fojEnd2);
                b.ResolveLabel(fojTopLbl2);

                b.AddOp2(Opcode.Integer, 0, fojFound2);
                b.AddOp2(Opcode.Rewind, leftCursor2, fojAEnd2);
                b.ResolveLabel(fojATop2);
                if (joinOnConds[i] != null)
                {
                    int onR2 = ctx.AllocTemp();
                    ExprCompiler.Compile(joinOnConds[i]!, onR2, ctx);
                    int skipMatch2 = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, onR2, skipMatch2);
                    b.AddOp2(Opcode.Integer, 1, fojFound2);
                    b.AddOp2(Opcode.Goto, 0, fojAEnd2);
                    b.ResolveLabel(skipMatch2);
                }
                else
                {
                    b.AddOp2(Opcode.Integer, 1, fojFound2);
                    b.AddOp2(Opcode.Goto, 0, fojAEnd2);
                }
                b.AddOp2(Opcode.Next, leftCursor2, fojATop2);
                b.ResolveLabel(fojAEnd2);

                b.AddOp2(Opcode.If, fojFound2, fojSkip2);
                b.AddOp2(Opcode.NullRow, leftCursor2, 0);
                for (int k = 0; k < nOrderBy; k++)
                    ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                for (int k = 0; k < nCols; k++)
                    ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                b.ResolveLabel(fojSkip2);
                b.AddOp2(Opcode.Next, rightCursor2, fojTopLbl2);
                b.ResolveLabel(fojEnd2);
            }

            int sortEndLabel = b.MakeLabel();

            if (matchingCompositeIndex != null)
            {
                b.AddOp4Str(Opcode.OpenIndex, indexCursorForOrder, 0, 0, matchingCompositeIndex.Name);
                b.AddOp2(Opcode.Rewind, indexCursorForOrder, sortEndLabel);
            }
            else
            {
                b.AddOp1(Opcode.SorterSort, sorterCursor);
                b.AddOp2(Opcode.Rewind, sorterCursor, sortEndLabel);
            }

            int resultBase = ctx.AllocTemp(Math.Max(nCols, 1));
            int obDistSetReg = -1;
            int obDistKeyReg = -1;
            if (sel.Distinct)
            {
                obDistSetReg = ctx.AllocTemp();
                obDistKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, obDistSetReg);
            }

            int sortLoopTop = b.Vdbe.NOp;

            int sortSkipLabel = -1;
            if (offsetReg >= 0)
            {
                int dontSkipL2 = b.MakeLabel();
                sortSkipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL2);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, sortSkipLabel);
                b.ResolveLabel(dontSkipL2);
            }

            if (matchingCompositeIndex != null)
            {
                int rowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, indexCursorForOrder, rowidReg);
                
                int idxSkipL = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, idxSkipL, rowidReg);
                
                for (int i = 0; i < nCols; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, resultBase + i, ctx);
                
                int sortDistSkipLabel = -1;
                if (sel.Distinct)
                {
                    sortDistSkipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.MakeRecord, resultBase, nCols, obDistKeyReg);
                    b.AddOp3(Opcode.EphHas, obDistSetReg, sortDistSkipLabel, obDistKeyReg);
                    b.AddOp3(Opcode.EphAdd, obDistSetReg, 0, obDistKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);

                int sortLimitHitLabel = -1;
                if (limitReg >= 0)
                {
                    sortLimitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, sortLimitHitLabel);
                }

                if (sel.Distinct) b.ResolveLabel(sortDistSkipLabel);
                if (offsetReg >= 0) b.ResolveLabel(sortSkipLabel);
                
                b.ResolveLabel(idxSkipL);
                b.AddOp2(Opcode.Next, indexCursorForOrder, sortLoopTop);
                b.ResolveLabel(sortEndLabel);
                if (limitReg >= 0) b.ResolveLabel(sortLimitHitLabel);
            }
            else
            {
                // Sorter-based: extract from sorter
                b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, nCols);

                int sortDistSkipLabel = -1;
                if (sel.Distinct)
                {
                    sortDistSkipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.MakeRecord, resultBase, nCols, obDistKeyReg);
                    b.AddOp3(Opcode.EphHas, obDistSetReg, sortDistSkipLabel, obDistKeyReg);
                    b.AddOp3(Opcode.EphAdd, obDistSetReg, 0, obDistKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);

                int sortLimitHitLabel = -1;
                if (limitReg >= 0)
                {
                    sortLimitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, sortLimitHitLabel);
                }

                if (sel.Distinct) b.ResolveLabel(sortDistSkipLabel);
                if (offsetReg >= 0) b.ResolveLabel(sortSkipLabel);

                b.AddOp2(Opcode.SorterNext, sorterCursor, sortLoopTop);
                b.ResolveLabel(sortEndLabel);
                if (limitReg >= 0) b.ResolveLabel(sortLimitHitLabel);
            }
            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
        }
        else
        {

            int resultBase = ctx.AllocTemp(nCols);
            for (int i = 0; i < nCols; i++)
                b.AddOp2(Opcode.Null, 0, resultBase + i);


            bool hasAggOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0;
            int nAggOrderBy = hasAggOrderBy ? sel.OrderBy!.Count : 0;
            int aggOutSorterCur = -1;
            int aggOutSortBase = -1;
            if (hasAggOrderBy)
            {
                aggOutSorterCur = cursorCount++;
                b.AllocCursor(aggOutSorterCur + 1);
                var descFlagsOut = new int[nAggOrderBy];
                for (int k = 0; k < nAggOrderBy; k++)
                    descFlagsOut[k] = sel.OrderBy![k].Desc ? 1 : 0;
                b.AddOp4(Opcode.SorterOpen, aggOutSorterCur, nAggOrderBy, 0,
                         new P4Union { Ai = descFlagsOut }, P4Type.IntArray);
                aggOutSortBase = ctx.AllocTemp(nAggOrderBy + nCols);
            }

            bool hasGroupBy = sel.GroupBy != null && sel.GroupBy.Count > 0;
            int nGroupBy = hasGroupBy ? sel.GroupBy!.Count : 0;

            var aggInfoList = new List<(int ci, string fn, int na, bool star, int slot)>(nCols);
            var nonAggInfoList = new List<(int ci, int slot)>(nCols);
            int totalAggSlots = 0, totalNonAggSlots = 0;
            for (int i = 0; i < nCols; i++)
            {
                var ex = resultExprs[i].Expression;
                if (IsAggCall(ex))
                {
                    string fn = ex!.Name ?? "count";
                    bool star = fn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                  && ex.Args?.Count == 1 && ex.Args[0].Kind == ExprKind.Star;
                    int na = star ? 0 : (ex.Args?.Count ?? 0);
                    aggInfoList.Add((i, fn, na, star, totalAggSlots));
                    totalAggSlots += na;
                }
                else
                {
                    nonAggInfoList.Add((i, totalNonAggSlots));
                    totalNonAggSlots++;
                }
            }
            var hiddenWrappedAggs = new List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)>();
            var hiddenWrappedAggKeyMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var wrappedAggColSet = new HashSet<int>();
            int hiddenWrappedArgSlots = 0;

            var aggExprKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ci, _, _, _, _) in aggInfoList)
                aggExprKeySet.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));

            var nestedAggExprs = new List<Expr>();
            foreach (var (ciW, _) in nonAggInfoList)
            {
                nestedAggExprs.Clear();
                CollectAggCalls(resultExprs[ciW].Expression, nestedAggExprs);
                if (nestedAggExprs.Count == 0) continue;
                wrappedAggColSet.Add(ciW);
                foreach (var na in nestedAggExprs)
                {
                    string naKey = StatementSerializer.ExprToSql(na);
                    if (hiddenWrappedAggKeyMap.ContainsKey(naKey)) continue;
                    if (aggExprKeySet.Contains(naKey))
                    {
                        hiddenWrappedAggKeyMap[naKey] = -1;
                        continue;
                    }
                    string naFn = na.Name ?? "count";
                    bool naStar = naFn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                  && na.Args?.Count == 1 && na.Args[0].Kind == ExprKind.Star;
                    int naArgs = naStar ? 0 : (na.Args?.Count ?? 0);
                    hiddenWrappedAggKeyMap[naKey] = hiddenWrappedAggs.Count;
                    hiddenWrappedAggs.Add((naFn, naArgs, naStar, hiddenWrappedArgSlots, 0, na));
                    hiddenWrappedArgSlots += naArgs;
                }
            }

            var filterSlotMap = new Dictionary<int, int>();
            int totalFilterSlots = 0;
            foreach (var (ci, _, _, _, _) in aggInfoList)
                if (resultExprs[ci].Expression?.Filter != null)
                    filterSlotMap[ci] = totalFilterSlots++;

            int totalDataCols = totalAggSlots + totalNonAggSlots + hiddenWrappedArgSlots + totalFilterSlots;
            int totalSorterCols = nGroupBy + totalDataCols;

            var joinOnCondsA = new Expr?[cursorMap.Count];
            var matchedRegsA = new int[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) matchedRegsA[i] = -1;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                var fi = sel.From[i];
                joinOnCondsA[i] = BuildJoinCondExpr(fi);
                if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                    matchedRegsA[i] = ctx.AllocTemp();
            }

            var rowidProbeExprA = new Expr?[cursorMap.Count];
            var indexProbeA = new IndexJoinProbe?[cursorMap.Count];
            var idxProbeCursorA = new int[cursorMap.Count];
            var idxProbeKeyRegA = new int[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) { idxProbeCursorA[i] = -1; idxProbeKeyRegA[i] = -1; }
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                TableInfo? innerTiA = null;
                int innerCurA = cursorMap[i].cursor;
                foreach (var (_, t, c) in ctx.Tables) if (c == innerCurA) { innerTiA = t; break; }
                if (matchedRegsA[i] < 0)
                    rowidProbeExprA[i] = TryGetRowidJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx);
                if (rowidProbeExprA[i] == null)
                    indexProbeA[i] = TryGetIndexJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx, schema);
            }

            if (hasGroupBy)
            {

                int groupSorterCur = cursorCount++;
                b.AllocCursor(groupSorterCur + 1);
                b.AddOp4(Opcode.SorterOpen, groupSorterCur, nGroupBy, 0,
                         new P4Union { Ai = new int[nGroupBy] }, P4Type.IntArray);

                int grpSortBase = ctx.AllocTemp(Math.Max(totalSorterCols, 1));

                var grpLoopTops = new List<int>();
                if (cursorMap.Count > 0)
                {
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (indexProbeA[i] != null)
                        {
                            idxProbeCursorA[i] = cursorCount++;
                            b.AllocCursor(idxProbeCursorA[i] + 1);
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.Value.IndexName);
                            idxProbeKeyRegA[i] = ctx.AllocTemp();
                        }
                    }
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                    grpLoopTops.Add(b.Vdbe.NOp);
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 0, matchedRegsA[i]);
                        if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJG))
                        {
                            for (int ai = 0; ai < tvfJG.args.Count; ai++)
                                ExprCompiler.Compile(tvfJG.args[ai], tvfJG.argReg + ai, ctx);
                            if (tvfJG.args.Count == 0) b.AddOp2(Opcode.Null, 0, tvfJG.argReg);
                            b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJG.argReg, tvfJG.args.Count, tvfJG.funcName);
                        }
                        if (rowidProbeExprA[i] != null)
                        {
                            grpLoopTops.Add(-1);
                        }
                        else if (indexProbeA[i] != null)
                        {
                            ExprCompiler.Compile(indexProbeA[i]!.Value.OuterKeyExpr, idxProbeKeyRegA[i], ctx);
                            if (matchedRegsA[i] >= 0)
                                b.AddOp2(Opcode.IsNull, idxProbeKeyRegA[i], cursorMap[i].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], 1);
                            grpLoopTops.Add(b.Vdbe.NOp);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                            grpLoopTops.Add(b.Vdbe.NOp);
                        }
                    }
                }

                int grpSkipLabel = b.MakeLabel();
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (joinOnCondsA[i] == null)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    if (rowidProbeExprA[i] != null)
                    {
                        int rowidR = ctx.AllocTemp();
                        ExprCompiler.Compile(rowidProbeExprA[i]!, rowidR, ctx);
                        b.AddOp2(Opcode.MustBeInt, rowidR, grpSkipLabel);
                        b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, grpSkipLabel, rowidR);
                        continue;
                    }
                    if (indexProbeA[i] != null)
                    {
                        b.AddOp4Int(Opcode.IdxGT, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], 1);
                        int rowidR3 = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, idxProbeCursorA[i], rowidR3);
                        b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, grpSkipLabel, rowidR3);
                        if (indexProbeA[i]!.Value.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            ExprCompiler.Compile(indexProbeA[i]!.Value.Residual!, cRr, ctx);
                            b.AddOp2(Opcode.IfNot, cRr, grpSkipLabel);
                        }
                        if (matchedRegsA[i] >= 0)
                            b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    int cR = ctx.AllocTemp();
                    ExprCompiler.Compile(joinOnCondsA[i]!, cR, ctx);
                    b.AddOp2(Opcode.IfNot, cR, grpSkipLabel);
                    if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                }

                if (sel.Where != null)
                {
                    int cR = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Where, cR, ctx);
                    b.AddOp2(Opcode.IfNot, cR, grpSkipLabel);
                }

                for (int k = 0; k < nGroupBy; k++)
                    ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
                foreach (var (ci, fn, na, star, slot) in aggInfoList)
                {
                    int actualNA = star ? 0 : na;
                    for (int j = 0; j < actualNA; j++)
                        ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                                             grpSortBase + nGroupBy + slot + j, ctx);
                }
                foreach (var (ci2, slot2) in nonAggInfoList)
                    ExprCompiler.Compile(resultExprs[ci2].Expression!,
                                         grpSortBase + nGroupBy + totalAggSlots + slot2, ctx);

                foreach (var (wfnPh1, wNAPh1, wStarPh1, wArgSlotPh1, _, wAggExprPh1) in hiddenWrappedAggs)
                {
                    if (!wStarPh1 && wAggExprPh1.Args != null)
                        for (int j = 0; j < wNAPh1 && j < wAggExprPh1.Args.Count; j++)
                            ExprCompiler.Compile(wAggExprPh1.Args[j],
                                grpSortBase + nGroupBy + totalAggSlots + totalNonAggSlots + wArgSlotPh1 + j, ctx);
                }

                int filterBaseOffset = nGroupBy + totalAggSlots + totalNonAggSlots + hiddenWrappedArgSlots;
                foreach (var (ciF, fSlotF) in filterSlotMap)
                    ExprCompiler.Compile(resultExprs[ciF].Expression!.Filter!,
                        grpSortBase + filterBaseOffset + fSlotF, ctx);

                b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
                b.ResolveLabel(grpSkipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cur, endLbl) = cursorMap[i];
                    if (i > 0 && grpLoopTops[i] < 0)
                    {
                        b.ResolveLabel(endLbl);
                        continue;
                    }
                    int nextCursorG = (i > 0 && indexProbeA[i] != null) ? idxProbeCursorA[i] : cur;
                    b.AddOp2(Opcode.Next, nextCursorG, grpLoopTops[i]);
                    b.ResolveLabel(endLbl);

                    if (i > 0 && matchedRegsA[i] >= 0)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegsA[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cur, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        for (int k = 0; k < nGroupBy; k++)
                            ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
                        foreach (var (ci, fn, na, star, slot) in aggInfoList)
                        {
                            int actualNA = star ? 0 : na;
                            for (int j = 0; j < actualNA; j++)
                                ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                                                     grpSortBase + nGroupBy + slot + j, ctx);
                        }
                        foreach (var (ci2, slot2) in nonAggInfoList)
                            ExprCompiler.Compile(resultExprs[ci2].Expression!,
                                                 grpSortBase + nGroupBy + totalAggSlots + slot2, ctx);
                        foreach (var (wfnPh1, wNAPh1, wStarPh1, wArgSlotPh1, _, wAggExprPh1) in hiddenWrappedAggs)
                        {
                            if (!wStarPh1 && wAggExprPh1.Args != null)
                                for (int j = 0; j < wNAPh1 && j < wAggExprPh1.Args.Count; j++)
                                    ExprCompiler.Compile(wAggExprPh1.Args[j],
                                        grpSortBase + nGroupBy + totalAggSlots + totalNonAggSlots + wArgSlotPh1 + j, ctx);
                        }
                        int filterBaseOffsetN = nGroupBy + totalAggSlots + totalNonAggSlots + hiddenWrappedArgSlots;
                        foreach (var (ciF, fSlotF) in filterSlotMap)
                            ExprCompiler.Compile(resultExprs[ciF].Expression!.Filter!,
                                grpSortBase + filterBaseOffsetN + fSlotF, ctx);
                        b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
                        b.ResolveLabel(afterNullL);
                    }
                }

                b.AddOp1(Opcode.SorterSort, groupSorterCur);
                int grpEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, groupSorterCur, grpEndLabel);

                int prevKeyBase = ctx.AllocTemp(nGroupBy);
                int curKeyBase = ctx.AllocTemp(nGroupBy);
                int firstRowFlagReg = ctx.AllocTemp();
                int dataRegBase = ctx.AllocTemp(Math.Max(totalDataCols, 1));
                for (int k = 0; k < nGroupBy; k++) b.AddOp2(Opcode.Null, 0, prevKeyBase + k);
                b.AddOp2(Opcode.Integer, 1, firstRowFlagReg);


                for (int h = 0; h < hiddenWrappedAggs.Count; h++)
                {
                    int hr = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, hr);
                    var (fn, nA, star, argSlot, _, aggExpr) = hiddenWrappedAggs[h];
                    hiddenWrappedAggs[h] = (fn, nA, star, argSlot, hr, aggExpr);
                }

                var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var (ciH, _, _, _, _) in aggInfoList)
                {
                    string k2 = StatementSerializer.ExprToSql(resultExprs[ciH].Expression);
                    havingMap[k2] = resultBase + ciH;

                    string? alias2 = resultExprs[ciH].Alias;
                    if (!string.IsNullOrEmpty(alias2))
                        havingMap[alias2] = resultBase + ciH;
                }
                for (int k = 0; k < nGroupBy; k++)
                {
                    string k2 = StatementSerializer.ExprToSql(sel.GroupBy![k]);
                    havingMap[k2] = prevKeyBase + k;
                }


                foreach (var (fn, nA, star, argSlot, hidReg, aggExpr) in hiddenWrappedAggs)
                {
                    string hKey = StatementSerializer.ExprToSql(aggExpr);
                    havingMap[hKey] = hidReg;
                }

                foreach (var (naKey, idx) in hiddenWrappedAggKeyMap)
                {
                    if (idx != -1) continue;
                    foreach (var (ci, _, _, _, _) in aggInfoList)
                    {
                        if (string.Equals(StatementSerializer.ExprToSql(resultExprs[ci].Expression), naKey, StringComparison.OrdinalIgnoreCase))
                        {
                            havingMap[naKey] = resultBase + ci;
                            break;
                        }
                    }
                }

                foreach (var (ci2, _) in nonAggInfoList)
                {
                    if (!wrappedAggColSet.Contains(ci2)) continue;
                    string? wAlias = resultExprs[ci2].Alias;
                    if (!string.IsNullOrEmpty(wAlias))
                        havingMap[wAlias] = resultBase + ci2;
                }

                var hiddenHavingAggs = new List<(string fn, int hidReg)>();
                if (sel.Having != null)
                {
                    var havingAggExprs = new List<Expr>();
                    CollectAggCalls(sel.Having, havingAggExprs);
                    var inSelectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (ci, _, _, _, _) in aggInfoList)
                        inSelectKeys.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));
                    foreach (var aggExpr in havingAggExprs)
                    {
                        string hKey = StatementSerializer.ExprToSql(aggExpr);
                        if (!inSelectKeys.Contains(hKey))
                        {
                            string hFn = aggExpr.Name ?? "count";
                            bool hStar = hFn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && aggExpr.Args?.Count == 1
                                           && aggExpr.Args[0].Kind == ExprKind.Star;
                            if (hStar)
                            {
                                int hidReg = ctx.AllocTemp();
                                b.AddOp2(Opcode.Null, 0, hidReg);
                                havingMap[hKey] = hidReg;
                                hiddenHavingAggs.Add((hFn, hidReg));
                            }
                        }
                    }
                }

                int grpReadTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.SorterKeys, groupSorterCur, curKeyBase, nGroupBy);

                int grpAccLabel = b.MakeLabel();

                b.AddOp2(Opcode.If, firstRowFlagReg, grpAccLabel);

                int grpChangedLabel = b.MakeLabel();
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp3(Opcode.Ne, curKeyBase + k, grpChangedLabel, prevKeyBase + k);
                b.AddOp2(Opcode.Goto, 0, grpAccLabel);

                b.ResolveLabel(grpChangedLabel);
                foreach (var (ci3, fn3, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci3, resultBase + ci3, 0, fn3);
                foreach (var (hfn3, hReg3) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggFinal, hReg3, hReg3, 0, hfn3);

                foreach (var (wfn, _, _, _, wHidReg, wAggExpr) in hiddenWrappedAggs)
                    b.AddOp4Str(Opcode.AggFinal, wHidReg, wHidReg, 0, wfn);
                if (wrappedAggColSet.Count > 0)
                {
                    var savedMap = ctx.HavingResultMap;
                    ctx.HavingResultMap = havingMap;
                    foreach (var (ci2w, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci2w))
                            ExprCompiler.Compile(resultExprs[ci2w].Expression!, resultBase + ci2w, ctx);
                    ctx.HavingResultMap = savedMap;
                }
                EmitHavingAndResult(sel, resultBase, nCols, grpEndLabel, ctx, b, havingMap,
                    aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy);

                for (int i = 0; i < nCols; i++) b.AddOp2(Opcode.Null, 0, resultBase + i);

                b.ResolveLabel(grpAccLabel);
                b.AddOp2(Opcode.Integer, 0, firstRowFlagReg);
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (totalDataCols > 0)
                    b.AddOp3(Opcode.SorterData, groupSorterCur, dataRegBase, totalDataCols);
                foreach (var (ci4, fn4, na4, star4, slot4) in aggInfoList)
                {
                    int actualNA = star4 ? 0 : na4;
                    int? fSkip = null;
                    if (filterSlotMap.TryGetValue(ci4, out int fSlot4))
                    {

                        int fBoolReg = dataRegBase + totalAggSlots + totalNonAggSlots + hiddenWrappedArgSlots + fSlot4;
                        fSkip = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, fBoolReg, fSkip.Value);
                    }
                    b.AddOp4Str(Opcode.AggStep, actualNA,
                                 actualNA > 0 ? dataRegBase + slot4 : 0,
                                 resultBase + ci4, fn4);
                    if (fSkip.HasValue) b.ResolveLabel(fSkip.Value);
                }
                foreach (var (ci5, slot5) in nonAggInfoList)
                    b.AddOp2(Opcode.SCopy,
                              dataRegBase + totalAggSlots + slot5, resultBase + ci5);

                foreach (var (hfnA, hRegA) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggStep, 0, 0, hRegA, hfnA);

                foreach (var (wfnS, wNA, wStar, wArgSlot, wHidRegS, _) in hiddenWrappedAggs)
                {
                    int dataArgBase = wStar ? 0 : (dataRegBase + totalAggSlots + totalNonAggSlots + wArgSlot);
                    b.AddOp4Str(Opcode.AggStep, wNA, dataArgBase, wHidRegS, wfnS);
                }

                b.AddOp2(Opcode.SorterNext, groupSorterCur, grpReadTop);

                foreach (var (ci6, fn6, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci6, resultBase + ci6, 0, fn6);
                foreach (var (hfn6, hReg6) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggFinal, hReg6, hReg6, 0, hfn6);

                foreach (var (wfn6, _, _, _, wHidReg6, _) in hiddenWrappedAggs)
                    b.AddOp4Str(Opcode.AggFinal, wHidReg6, wHidReg6, 0, wfn6);
                if (wrappedAggColSet.Count > 0)
                {
                    var savedMap6 = ctx.HavingResultMap;
                    ctx.HavingResultMap = havingMap;
                    foreach (var (ci2w6, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci2w6))
                            ExprCompiler.Compile(resultExprs[ci2w6].Expression!, resultBase + ci2w6, ctx);
                    ctx.HavingResultMap = savedMap6;
                }
                EmitHavingAndResult(sel, resultBase, nCols, grpEndLabel, ctx, b, havingMap,
                    aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy);
                b.ResolveLabel(grpEndLabel);
            }
            else
            {

                var noGrpHidRegs = new int[hiddenWrappedAggs.Count];
                for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                {
                    noGrpHidRegs[wh] = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, noGrpHidRegs[wh]);
                }

                var loopTops = new List<int>();
                if (cursorMap.Count > 0)
                {
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (indexProbeA[i] != null)
                        {
                            idxProbeCursorA[i] = cursorCount++;
                            b.AllocCursor(idxProbeCursorA[i] + 1);
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.Value.IndexName);
                            idxProbeKeyRegA[i] = ctx.AllocTemp();
                        }
                    }
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                    loopTops.Add(b.Vdbe.NOp);
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 0, matchedRegsA[i]);
                        if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJN))
                        {
                            for (int ai = 0; ai < tvfJN.args.Count; ai++)
                                ExprCompiler.Compile(tvfJN.args[ai], tvfJN.argReg + ai, ctx);
                            if (tvfJN.args.Count == 0) b.AddOp2(Opcode.Null, 0, tvfJN.argReg);
                            b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJN.argReg, tvfJN.args.Count, tvfJN.funcName);
                        }
                        if (rowidProbeExprA[i] != null)
                        {
                            loopTops.Add(-1);
                        }
                        else if (indexProbeA[i] != null)
                        {
                            ExprCompiler.Compile(indexProbeA[i]!.Value.OuterKeyExpr, idxProbeKeyRegA[i], ctx);
                            if (matchedRegsA[i] >= 0)
                                b.AddOp2(Opcode.IsNull, idxProbeKeyRegA[i], cursorMap[i].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], 1);
                            loopTops.Add(b.Vdbe.NOp);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                            loopTops.Add(b.Vdbe.NOp);
                        }
                    }
                }

                int skipLabel = b.MakeLabel();
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (joinOnCondsA[i] == null)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    if (rowidProbeExprA[i] != null)
                    {
                        int rowidR = ctx.AllocTemp();
                        ExprCompiler.Compile(rowidProbeExprA[i]!, rowidR, ctx);
                        b.AddOp2(Opcode.MustBeInt, rowidR, skipLabel);
                        b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR);
                        continue;
                    }
                    if (indexProbeA[i] != null)
                    {
                        b.AddOp4Int(Opcode.IdxGT, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], 1);
                        int rowidR4 = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, idxProbeCursorA[i], rowidR4);
                        b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR4);
                        if (indexProbeA[i]!.Value.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            ExprCompiler.Compile(indexProbeA[i]!.Value.Residual!, cRr, ctx);
                            b.AddOp2(Opcode.IfNot, cRr, skipLabel);
                        }
                        if (matchedRegsA[i] >= 0)
                            b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    int condR = ctx.AllocTemp();
                    ExprCompiler.Compile(joinOnCondsA[i]!, condR, ctx);
                    b.AddOp2(Opcode.IfNot, condR, skipLabel);
                    if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                }

                if (sel.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                for (int i = 0; i < nCols; i++)
                {
                    var expr = resultExprs[i].Expression;
                    if (IsAggCall(expr))
                    {
                        string funcName = expr!.Name ?? "count";
                        bool isCountStar = funcName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                             && expr.Args?.Count == 1
                                             && expr.Args[0].Kind == ExprKind.Star;
                        int nArgs = isCountStar ? 0 : (expr.Args?.Count ?? 0);
                        int argBase = nArgs > 0 ? ctx.AllocTemp(nArgs) : 0;
                        for (int j = 0; j < nArgs; j++)
                            ExprCompiler.Compile(expr.Args![j], argBase + j, ctx);
                        int? filterSkip = null;
                        if (expr.Filter != null)
                        {
                            int filterReg = ctx.AllocTemp();
                            ExprCompiler.Compile(expr.Filter, filterReg, ctx);
                            filterSkip = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
                        }
                        b.AddOp4Str(Opcode.AggStep, nArgs, argBase, resultBase + i, funcName);
                        if (filterSkip.HasValue) b.ResolveLabel(filterSkip.Value);
                    }
                    else if (wrappedAggColSet.Contains(i))
                    {

                    }
                    else
                    {
                        ExprCompiler.Compile(expr!, resultBase + i, ctx);
                    }
                }

                for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                {
                    var (wfn, wNA, wStar, _, _, wAggExpr) = hiddenWrappedAggs[wh];
                    int argReg = wStar ? 0 : ctx.AllocTemp(Math.Max(wNA, 1));
                    if (!wStar && wAggExpr.Args != null)
                        for (int j = 0; j < wNA && j < wAggExpr.Args.Count; j++)
                            ExprCompiler.Compile(wAggExpr.Args[j], argReg + j, ctx);
                    b.AddOp4Str(Opcode.AggStep, wNA, argReg, noGrpHidRegs[wh], wfn);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] < 0)
                    {
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    int nextCursorN = (i > 0 && indexProbeA[i] != null) ? idxProbeCursorA[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursorN, loopTops[i]);
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegsA[i] >= 0)
                    {
                        int afterNullLA = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegsA[i], afterNullLA);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        for (int ci3 = 0; ci3 < nCols; ci3++)
                        {
                            var expr3 = resultExprs[ci3].Expression;
                            if (!IsAggCall(expr3)) continue;
                            string fn3 = expr3!.Name ?? "count";
                            bool isStar3 = fn3.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && expr3.Args?.Count == 1
                                           && expr3.Args[0].Kind == ExprKind.Star;
                            int nArgs3 = isStar3 ? 0 : (expr3.Args?.Count ?? 0);
                            int argBase3 = nArgs3 > 0 ? ctx.AllocTemp(nArgs3) : 0;
                            for (int j3 = 0; j3 < nArgs3; j3++)
                                ExprCompiler.Compile(expr3.Args![j3], argBase3 + j3, ctx);
                            b.AddOp4Str(Opcode.AggStep, nArgs3, argBase3, resultBase + ci3, fn3);
                        }
                        b.ResolveLabel(afterNullLA);
                    }
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    var fi2 = sel.From[i];
                    if ((fi2.Join & JoinType.Full) == 0) continue;

                    int leftCursorA = cursorMap[i - 1].cursor;
                    int rightCursorA = cursorMap[i].cursor;

                    int fojEndA = b.MakeLabel();
                    int fojTopA = b.MakeLabel();
                    int fojAEndA = b.MakeLabel();
                    int fojATopA = b.MakeLabel();
                    int fojFoundA = ctx.AllocTemp();
                    int fojSkipA = b.MakeLabel();

                    b.AddOp2(Opcode.Rewind, rightCursorA, fojEndA);
                    b.ResolveLabel(fojTopA);

                    b.AddOp2(Opcode.Integer, 0, fojFoundA);
                    b.AddOp2(Opcode.Rewind, leftCursorA, fojAEndA);
                    b.ResolveLabel(fojATopA);
                    if (joinOnCondsA[i] != null)
                    {
                        int onRA = ctx.AllocTemp();
                        ExprCompiler.Compile(joinOnCondsA[i]!, onRA, ctx);
                        int skipAMatchA = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, onRA, skipAMatchA);
                        b.AddOp2(Opcode.Integer, 1, fojFoundA);
                        b.AddOp2(Opcode.Goto, 0, fojAEndA);
                        b.ResolveLabel(skipAMatchA);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Integer, 1, fojFoundA);
                        b.AddOp2(Opcode.Goto, 0, fojAEndA);
                    }
                    b.AddOp2(Opcode.Next, leftCursorA, fojATopA);
                    b.ResolveLabel(fojAEndA);

                    b.AddOp2(Opcode.If, fojFoundA, fojSkipA);

                    b.AddOp2(Opcode.NullRow, leftCursorA, 0);

                    for (int ci2 = 0; ci2 < nCols; ci2++)
                    {
                        var expr2 = resultExprs[ci2].Expression;
                        if (IsAggCall(expr2))
                        {
                            string fn2 = expr2!.Name ?? "count";
                            bool isStar2 = fn2.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && expr2.Args?.Count == 1
                                           && expr2.Args[0].Kind == ExprKind.Star;
                            int nArgs2 = isStar2 ? 0 : (expr2.Args?.Count ?? 0);
                            int argBase2 = nArgs2 > 0 ? ctx.AllocTemp(nArgs2) : 0;
                            for (int j2 = 0; j2 < nArgs2; j2++)
                                ExprCompiler.Compile(expr2.Args![j2], argBase2 + j2, ctx);
                            b.AddOp4Str(Opcode.AggStep, nArgs2, argBase2, resultBase + ci2, fn2);
                        }
                    }
                    b.ResolveLabel(fojSkipA);
                    b.AddOp2(Opcode.Next, rightCursorA, fojTopA);
                    b.ResolveLabel(fojEndA);
                }

                foreach (var (ci, fn, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci, resultBase + ci, 0, fn);

                if (hiddenWrappedAggs.Count > 0)
                {
                    var noGrpHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                    {
                        var (wfn6, _, _, _, _, wAggExpr6) = hiddenWrappedAggs[wh];
                        b.AddOp4Str(Opcode.AggFinal, noGrpHidRegs[wh], noGrpHidRegs[wh], 0, wfn6);
                        string hKey6 = StatementSerializer.ExprToSql(wAggExpr6);
                        noGrpHavingMap[hKey6] = noGrpHidRegs[wh];
                    }
                    var savedMap6 = ctx.HavingResultMap;
                    ctx.HavingResultMap = noGrpHavingMap;
                    foreach (var (ci6, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci6))
                            ExprCompiler.Compile(resultExprs[ci6].Expression!, resultBase + ci6, ctx);
                    ctx.HavingResultMap = savedMap6;
                }

                int havSkip = -1;
                if (sel.Having != null)
                {
                    int hav = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Having, hav, ctx);
                    havSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, hav, havSkip);
                }
                if (hasAggOrderBy)
                {

                    var noGrpObMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (ciH, _, _, _, _) in aggInfoList)
                    {
                        string k2 = StatementSerializer.ExprToSql(resultExprs[ciH].Expression);
                        noGrpObMap[k2] = resultBase + ciH;
                        string? alias2 = resultExprs[ciH].Alias;
                        if (!string.IsNullOrEmpty(alias2))
                            noGrpObMap[alias2] = resultBase + ciH;
                    }

                    foreach (var (ciN, _) in nonAggInfoList)
                    {
                        string? alias3 = resultExprs[ciN].Alias;
                        if (!string.IsNullOrEmpty(alias3))
                            noGrpObMap[alias3] = resultBase + ciN;
                    }
                    var savedMapOb = ctx.HavingResultMap;
                    ctx.HavingResultMap = noGrpObMap;
                    for (int k = 0; k < nAggOrderBy; k++)
                        ExprCompiler.Compile(sel.OrderBy![k].Expr, aggOutSortBase + k, ctx);
                    ctx.HavingResultMap = savedMapOb;
                    for (int k = 0; k < nCols; k++)
                        b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                    b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
                }
                else
                {
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                }
                if (havSkip != -1) b.ResolveLabel(havSkip);
            }


            if (hasAggOrderBy)
            {
                int aggDrainEndLabel = b.MakeLabel();
                b.AddOp1(Opcode.SorterSort, aggOutSorterCur);
                b.AddOp2(Opcode.Rewind, aggOutSorterCur, aggDrainEndLabel);
                int aggDrainTop = b.Vdbe.NOp;
                int drainBase = ctx.AllocTemp(nCols);

                b.AddOp3(Opcode.SorterData, aggOutSorterCur, drainBase, nCols);
                b.AddOp2(Opcode.ResultRow, drainBase, nCols);
                b.AddOp2(Opcode.SorterNext, aggOutSorterCur, aggDrainTop);
                b.ResolveLabel(aggDrainEndLabel);
            }
        }

        b.AddOp0(Opcode.Halt);

        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string colName = resultExprs[i].Alias
                ?? ExprToName(resultExprs[i].Expression)
                ?? $"col{i}";
            b.SetColName(i, 0, colName);
        }
    }

    private static void EmitHavingAndResult(Select sel, int resultBase, int nCols,
                                             int skipTarget, CompileContext ctx, VdbeBuilder b,
                                             Dictionary<string, int>? havingMap = null,
                                             int aggOutSorterCur = -1, int nAggOrderBy = 0,
                                             int aggOutSortBase = -1,
                                             List<OrderByItem>? orderBy = null)
    {
        void EmitOutput()
        {
            if (aggOutSorterCur >= 0)
            {
                var savedMap = ctx.HavingResultMap;
                ctx.HavingResultMap = havingMap;
                for (int k = 0; k < nAggOrderBy; k++)
                    ExprCompiler.Compile(orderBy![k].Expr, aggOutSortBase + k, ctx);
                ctx.HavingResultMap = savedMap;
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
            }
            else
            {
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);
            }
        }

        if (sel.Having != null)
        {
            var savedMap = ctx.HavingResultMap;
            ctx.HavingResultMap = havingMap;
            int hav = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Having, hav, ctx);
            ctx.HavingResultMap = savedMap;

            int skipEmit = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, hav, skipEmit);
            EmitOutput();
            b.ResolveLabel(skipEmit);
        }
        else
        {
            EmitOutput();
        }
    }

    internal static string? ExprLiteralString(Expr e)
    {
        if (e.Kind == ExprKind.Lit_String) return e.StrVal;
        if (e.Kind == ExprKind.Column) return e.Name;
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal.ToString();
        return null;
    }

    internal static long? ExprLiteralInt(Expr e)
    {
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal;
        if (e.Kind == ExprKind.Lit_String && long.TryParse(e.StrVal, out var v)) return v;
        if (e.Kind == ExprKind.Column && long.TryParse(e.Name, out var v2)) return v2;
        return null;
    }

    internal static List<ResultColumn> ExpandResultColumns(
        List<ResultColumn> cols, CompileContext ctx)
    {
        var result = new List<ResultColumn>();
        foreach (var rc in cols)
        {
            if (rc.IsStar)
            {

                foreach (var (_, table, _) in ctx.Tables)
                    foreach (var col in table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, Name = col.Name },
                            Alias = col.Name,
                        });

                if (ctx.Tables.Count == 0)
                    result.Add(rc);
            }
            else if (rc.TableStar != null)
            {
                var entry = ctx.Tables.Find(t =>
                    string.Equals(t.Alias, rc.TableStar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.Table.Name, rc.TableStar, StringComparison.OrdinalIgnoreCase));
                if (entry != default)
                    foreach (var col in entry.Table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, TableName = rc.TableStar, Name = col.Name },
                            Alias = col.Name,
                        });
                else
                    result.Add(rc);
            }
            else
            {
                result.Add(rc);
            }
        }

        if (result.Count == 0)
            result.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Null } });
        return result;
    }

    private static string? ExprToName(Expr? e)
    {
        if (e == null) return null;
        return e.Kind switch
        {
            ExprKind.Column => e.Name,
            ExprKind.Function => e.Name,
            ExprKind.Rowid => "rowid",
            ExprKind.Variable => e.VarName ?? $"?{e.VarNumber}",
            _ => null,
        };
    }


    private static void ResolveOrderByAliases(List<OrderByItem>? orderBy, List<ResultColumn> resultExprs)
    {
        if (orderBy == null) return;
        for (int k = 0; k < orderBy.Count; k++)
        {
            var oi = orderBy[k];
            if (oi.Expr.Kind != ExprKind.Column || oi.Expr.TableName != null) continue;
            string name = oi.Expr.Name ?? "";
            for (int i = 0; i < resultExprs.Count; i++)
            {
                var rc = resultExprs[i];
                if (rc.Alias != null && string.Equals(rc.Alias, name, StringComparison.OrdinalIgnoreCase)
                    && rc.Expression != null)
                {
                    oi.Expr = rc.Expression;
                    break;
                }
            }
        }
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

    internal static void EmitReturningFromRegs(
        List<ResultColumn> returning,
        int baseReg, int nCols,
        int rowidReg,
        TableInfo? table,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int nRet = returning.Count;
        int retBase = ctx.AllocTemp(nRet);
        for (int ri = 0; ri < nRet; ri++)
        {
            var rc = returning[ri];
            if (rc.IsStar)
            {

                for (int ci = 0; ci < nCols && ri + ci < nRet; ci++)
                    b.AddOp2(Opcode.SCopy, baseReg + ci, retBase + ri + ci);
                break;
            }
            else if (rc.Expression != null)
            {

                bool placed = false;
                if (rc.Expression.Kind == ExprKind.Column && table != null)
                {
                    int colIdx = table.ColumnIndex(rc.Expression.Name ?? "");
                    if (colIdx >= 0 && colIdx < nCols)
                    {
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx, retBase + ri);
                        placed = true;
                    }
                }
                if (!placed)
                    ExprCompiler.Compile(rc.Expression, retBase + ri, ctx);
            }
        }
        b.AddOp3(Opcode.ResultRow, retBase, nRet, 0);
    }

    private static bool HasWindowFunc(Expr? e)
    {
        if (e == null) return false;
        if (e.Over != null) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (HasWindowFunc(a)) return true;
        return false;
    }

    private static void ResolveWindowNames(Expr? e, Dictionary<string, WindowSpec> named)
    {
        if (e == null) return;
        if (e.Over != null && e.Over.WindowName != null && e.Over.PartitionBy == null && e.Over.OrderBy == null)
        {
            if (named.TryGetValue(e.Over.WindowName, out var resolved))
            {
                var merged = new WindowSpec
                {
                    WindowName = resolved.WindowName,
                    PartitionBy = e.Over.PartitionBy ?? resolved.PartitionBy,
                    OrderBy = e.Over.OrderBy ?? resolved.OrderBy,
                    FrameType = e.Over.FrameType != WindowFrameType.Range ? e.Over.FrameType : resolved.FrameType,
                    FrameStart = resolved.FrameStart,
                    FrameStartOffset = resolved.FrameStartOffset,
                    FrameEnd = resolved.FrameEnd,
                    FrameEndOffset = resolved.FrameEndOffset,
                };
                e.Over = merged;
            }
        }
        if (e.Args != null)
            foreach (var a in e.Args)
                ResolveWindowNames(a, named);
    }

    private static List<OrderByItem>? GetWindowOrderBy(List<ResultColumn> cols)
    {
        foreach (var rc in cols)
        {
            var found = FindWindowFuncWithOverOrderBy(rc.Expression);
            if (found != null) return found.Over!.OrderBy;
        }
        return null;
    }

    private static List<Expr>? GetWindowPartitionBy(List<ResultColumn> cols)
    {
        foreach (var rc in cols)
        {
            var found = FindWindowFuncWithOverPartition(rc.Expression);
            if (found != null) return found.Over!.PartitionBy;
        }
        return null;
    }

    private static Expr? FindWindowFuncWithOverOrderBy(Expr? e)
    {
        if (e == null) return null;
        if (e.Over?.OrderBy != null) return e;
        if (e.Args != null)
            foreach (var a in e.Args)
            {
                var found = FindWindowFuncWithOverOrderBy(a);
                if (found != null) return found;
            }
        return null;
    }

    private static Expr? FindWindowFuncWithOverPartition(Expr? e)
    {
        if (e == null) return null;
        if (e.Over?.PartitionBy?.Count > 0) return e;
        if (e.Args != null)
            foreach (var a in e.Args)
            {
                var found = FindWindowFuncWithOverPartition(a);
                if (found != null) return found;
            }
        return null;
    }

    private static void CollectWindowFuncExprs(Expr? e, List<Expr> result)
    {
        if (e == null) return;
        if (e.Over != null) { result.Add(e); return; }
        if (e.Args != null)
            foreach (var a in e.Args)
                CollectWindowFuncExprs(a, result);
    }

    private static bool IsDefaultFrame(WindowSpec? spec)
    {
        if (spec == null) return true;
        if (spec.FrameType == WindowFrameType.Range && spec.FrameEnd == WindowFrameBound.CurrentRow)
            return false;
        return spec.FrameStart == WindowFrameBound.UnboundedPreceding
            && spec.FrameEnd == WindowFrameBound.CurrentRow
            && spec.FrameStartOffset == null
            && spec.FrameEndOffset == null;
    }

    private static void EmitPartitionEndScan(
        int wSorterCur, int wAbsRowIdxReg, int wPartEndReg,
        int wTotalRowsReg, int curKeyBase, int nPartitionBy,
        CompileContext ctx, VdbeBuilder b)
    {
        var scanNextReg = ctx.AllocTemp();
        var tempPKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, wPartEndReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, wPartEndReg, scanNextReg);
        b.AddOp2(Opcode.AddImm, scanNextReg, 1);
        b.AddOp3(Opcode.Ge, scanNextReg, scanDone, wTotalRowsReg);
        for (var k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, scanNextReg, tempPKeyReg, -(k + 1));
            b.AddOp3(Opcode.Ne, curKeyBase + k, scanDone, tempPKeyReg);
        }
        b.AddOp2(Opcode.SCopy, scanNextReg, wPartEndReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);
    }

    private static void EmitPartitionRowCountScan(
        int wSorterCur, int wAbsRowIdxReg, int wGlobalTotalReg,
        int curKeyBase, int nPartitionBy, int wPartRowsReg,
        CompileContext ctx, VdbeBuilder b)
    {
        b.AddOp2(Opcode.Integer, 1, wPartRowsReg);
        int scanPosReg = ctx.AllocTemp();
        int nextPosReg = ctx.AllocTemp();
        int tempKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanPosReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, scanPosReg, nextPosReg);
        b.AddOp2(Opcode.AddImm, nextPosReg, 1);
        b.AddOp3(Opcode.Ge, nextPosReg, scanDone, wGlobalTotalReg);
        for (int k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(k + 1));
            b.AddOp3(Opcode.Ne, curKeyBase + k, scanDone, tempKeyReg);
        }
        b.AddOp2(Opcode.AddImm, wPartRowsReg, 1);
        b.AddOp2(Opcode.SCopy, nextPosReg, scanPosReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);
    }

    private static void EmitCumeDistScan(
        int wSorterCur, int wAbsRowIdxReg, int wPartStartReg,
        int wGlobalTotalReg, int curKeyBase, int nPartitionBy, int nWinOrderBy,
        int wCumeDistNumReg, CompileContext ctx, VdbeBuilder b)
    {
        int scanPosReg = ctx.AllocTemp();
        int nextPosReg = ctx.AllocTemp();
        int tempKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanPosReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, scanPosReg, nextPosReg);
        b.AddOp2(Opcode.AddImm, nextPosReg, 1);
        b.AddOp3(Opcode.Ge, nextPosReg, scanDone, wGlobalTotalReg);
        for (int k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(k + 1));
            b.AddOp3(Opcode.Ne, curKeyBase + k, scanDone, tempKeyReg);
        }
        for (int k = 0; k < nWinOrderBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(nPartitionBy + k + 1));
            b.AddOp3(Opcode.Ne, curKeyBase + nPartitionBy + k, scanDone, tempKeyReg);
        }
        b.AddOp2(Opcode.SCopy, nextPosReg, scanPosReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);

        b.AddOp3(Opcode.Subtract, scanPosReg, wPartStartReg, wCumeDistNumReg);
        b.AddOp2(Opcode.AddImm, wCumeDistNumReg, 1);
    }

    private static void EmitFrameWindowAgg(
        int wSorterCur,
        int wAbsRowIdxReg,
        int wPartStartReg,
        int wTotalRowsReg,
        int wPartEndReg,
        string aggFn,
        int argDataCol,
        Expr? frameStartOffsetExpr,
        Expr? frameEndOffsetExpr,
        WindowFrameBound frameStartBound,
        WindowFrameBound frameEndBound,
        WindowFrameType frameType,
        int orderBySorterKeyIdx,
        int aggResultReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        var fn = aggFn.ToUpperInvariant();

        int frameStartReg = ctx.AllocTemp();
        int frameEndReg = ctx.AllocTemp();

        switch (frameStartBound)
        {
            case WindowFrameBound.UnboundedPreceding:
                b.AddOp2(Opcode.SCopy, wPartStartReg, frameStartReg);
                break;

            case WindowFrameBound.Preceding:
                if (frameType == WindowFrameType.Range && frameStartOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Subtract, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameStartReg);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    int prevR = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, scanR, prevR);
                    b.AddOp2(Opcode.AddImm, prevR, -1);
                    b.AddOp3(Opcode.Lt, prevR, scanDone, wPartStartReg);
                    int prevOrdR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, prevR, prevOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Lt, prevOrdR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, prevR, scanR);
                    b.AddOp2(Opcode.SCopy, prevR, frameStartReg);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameStartOffsetExpr != null)
                        ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Subtract, wAbsRowIdxReg, offR, frameStartReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, frameStartReg, clampL, wPartStartReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameStartReg);
                    b.ResolveLabel(clampL);
                }
                break;

            case WindowFrameBound.CurrentRow:
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameStartReg);
                if (frameType == WindowFrameType.Range && orderBySorterKeyIdx >= 0)
                {
                    var curOrdR2 = ctx.AllocTemp();
                    var peerIdxR2 = ctx.AllocTemp();
                    var prevIdxR2 = ctx.AllocTemp();
                    var prevOrdR2 = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR2, -(orderBySorterKeyIdx + 1));
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, peerIdxR2);
                    int bpTop = b.Vdbe.NOp;
                    int bpDone = b.MakeLabel();
                    b.AddOp2(Opcode.SCopy, peerIdxR2, prevIdxR2);
                    b.AddOp2(Opcode.AddImm, prevIdxR2, -1);
                    b.AddOp3(Opcode.Lt, prevIdxR2, bpDone, wPartStartReg);
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, prevIdxR2, prevOrdR2, -(orderBySorterKeyIdx + 1));
                    b.AddOp2(Opcode.IsNull, prevOrdR2, bpDone);
                    b.AddOp3(Opcode.Ne, curOrdR2, bpDone, prevOrdR2);
                    b.AddOp2(Opcode.SCopy, prevIdxR2, peerIdxR2);
                    b.AddOp2(Opcode.SCopy, prevIdxR2, frameStartReg);
                    b.AddOp2(Opcode.Goto, 0, bpTop);
                    b.ResolveLabel(bpDone);
                }
                break;

            case WindowFrameBound.Following:
                {
                    int offR = ctx.AllocTemp();
                    if (frameStartOffsetExpr != null)
                        ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Add, wAbsRowIdxReg, offR, frameStartReg);
                    break;
                }

            default:
                if (wPartEndReg >= 0)
                    b.AddOp2(Opcode.SCopy, wPartEndReg, frameStartReg);
                else if (wTotalRowsReg >= 0)
                {
                    b.AddOp2(Opcode.SCopy, wTotalRowsReg, frameStartReg);
                    b.AddOp2(Opcode.AddImm, frameStartReg, -1);
                }
                else
                    b.AddOp2(Opcode.Integer, 0x7fffffff, frameStartReg);
                break;
        }

        int maxEndReg = ctx.AllocTemp();
        if (wPartEndReg >= 0)
        {
            b.AddOp2(Opcode.SCopy, wPartEndReg, maxEndReg);
        }
        else if (wTotalRowsReg >= 0)
        {
            b.AddOp2(Opcode.SCopy, wTotalRowsReg, maxEndReg);
            b.AddOp2(Opcode.AddImm, maxEndReg, -1);
        }
        else
        {
            b.AddOp2(Opcode.Integer, 0x7fffffff, maxEndReg);
        }

        switch (frameEndBound)
        {
            case WindowFrameBound.UnboundedPreceding:
                b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                break;

            case WindowFrameBound.Preceding:
                if (frameType == WindowFrameType.Range && frameEndOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Subtract, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    b.AddOp3(Opcode.Gt, scanR, scanDone, wAbsRowIdxReg);
                    int nextR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, scanR, nextR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Lt, nextR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, scanR, frameEndReg);
                    b.AddOp2(Opcode.AddImm, scanR, 1);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameEndOffsetExpr != null)
                        ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Subtract, wAbsRowIdxReg, offR, frameEndReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, frameEndReg, clampL, wPartStartReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                    b.ResolveLabel(clampL);
                }
                break;

            case WindowFrameBound.CurrentRow:
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameEndReg);
                if (frameType == WindowFrameType.Range && orderBySorterKeyIdx >= 0)
                {
                    int curOrdR = ctx.AllocTemp();
                    int peerIdxR = ctx.AllocTemp();
                    int nextIdxR = ctx.AllocTemp();
                    int nextOrdR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, peerIdxR);
                    int peerTop = b.Vdbe.NOp;
                    int peerDone = b.MakeLabel();
                    b.AddOp2(Opcode.SCopy, peerIdxR, nextIdxR);
                    b.AddOp2(Opcode.AddImm, nextIdxR, 1);
                    b.AddOp3(Opcode.Gt, nextIdxR, peerDone, maxEndReg);
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextIdxR, nextOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp2(Opcode.IsNull, nextOrdR, peerDone);
                    b.AddOp3(Opcode.Ne, curOrdR, peerDone, nextOrdR);
                    b.AddOp2(Opcode.SCopy, nextIdxR, peerIdxR);
                    b.AddOp2(Opcode.SCopy, nextIdxR, frameEndReg);
                    b.AddOp2(Opcode.Goto, 0, peerTop);
                    b.ResolveLabel(peerDone);
                }
                break;

            case WindowFrameBound.Following:
                if (frameType == WindowFrameType.Range && frameEndOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    int scanOrdR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Add, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameEndReg);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    int nextR2 = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, scanR, nextR2);
                    b.AddOp2(Opcode.AddImm, nextR2, 1);
                    b.AddOp3(Opcode.Gt, nextR2, scanDone, maxEndReg);
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextR2, scanOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Gt, scanOrdR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, nextR2, scanR);
                    b.AddOp2(Opcode.SCopy, nextR2, frameEndReg);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameEndOffsetExpr != null)
                        ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Add, wAbsRowIdxReg, offR, frameEndReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Le, frameEndReg, clampL, maxEndReg);
                    b.AddOp2(Opcode.SCopy, maxEndReg, frameEndReg);
                    b.ResolveLabel(clampL);
                }
                break;

            default:
                b.AddOp2(Opcode.SCopy, maxEndReg, frameEndReg);
                break;
        }

        if (fn == "COUNT")
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
        }
        else if (fn == "AVG")
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
            b.AddOp2(Opcode.Integer, 0, aggResultReg + 1);
        }
        else if (fn is "MIN" or "MAX")
        {
            b.AddOp2(Opcode.Null, 0, aggResultReg);
        }
        else
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
        }

        int loopIdxReg = ctx.AllocTemp();
        int tempValReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, frameStartReg, loopIdxReg);

        int innerLoopTop = b.Vdbe.NOp;
        int innerEnd = b.MakeLabel();

        b.AddOp3(Opcode.Gt, loopIdxReg, innerEnd, frameEndReg);

        if (argDataCol >= 0)
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, loopIdxReg, tempValReg, argDataCol);

        switch (fn)
        {
            case "COUNT":
                if (argDataCol >= 0)
                {
                    int skipNullL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.AddImm, aggResultReg, 1);
                    b.ResolveLabel(skipNullL);
                }
                else
                    b.AddOp2(Opcode.AddImm, aggResultReg, 1);
                break;

            case "SUM":
            case "TOTAL":
                {
                    int skipNullL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp3(Opcode.Add, aggResultReg, tempValReg, aggResultReg);
                    b.ResolveLabel(skipNullL);
                    break;
                }

            case "AVG":
                {
                    int skipNullL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp3(Opcode.Add, aggResultReg, tempValReg, aggResultReg);
                    b.AddOp2(Opcode.AddImm, aggResultReg + 1, 1);
                    b.ResolveLabel(skipNullL);
                    break;
                }

            case "MIN":
                {
                    int skipNullL = b.MakeLabel();
                    int alreadySetL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.NotNull, aggResultReg, alreadySetL);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.AddOp2(Opcode.Goto, 0, skipNullL);
                    b.ResolveLabel(alreadySetL);

                    b.AddOp3(Opcode.Ge, tempValReg, skipNullL, aggResultReg);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.ResolveLabel(skipNullL);
                    break;
                }

            case "MAX":
                {
                    int skipNullL = b.MakeLabel();
                    int alreadySetL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.NotNull, aggResultReg, alreadySetL);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.AddOp2(Opcode.Goto, 0, skipNullL);
                    b.ResolveLabel(alreadySetL);

                    b.AddOp3(Opcode.Le, tempValReg, skipNullL, aggResultReg);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.ResolveLabel(skipNullL);
                    break;
                }
        }

        b.AddOp2(Opcode.AddImm, loopIdxReg, 1);
        b.AddOp2(Opcode.Goto, 0, innerLoopTop);
        b.ResolveLabel(innerEnd);
    }

    internal static bool ExprReferencesColumn(Expr? e, string colName)
    {
        if (e == null) return false;
        if (e.Kind == ExprKind.Column &&
            string.Equals(e.Name, colName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (e.LeftExpr != null && ExprReferencesColumn(e.LeftExpr, colName)) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (ExprReferencesColumn(a, colName)) return true;
        return false;
    }

    internal static void EmitStrictTypeChecks(TableInfo table, int baseReg, VdbeBuilder b)
    {

        for (int ci = 0; ci < table.Columns.Count; ci++)
        {
            var col = table.Columns[ci];
            if (col.IsGenerated) continue;
            string typeName = (col.TypeName ?? "ANY").ToUpperInvariant().Trim();

            int paren = typeName.IndexOf('(');
            if (paren >= 0) typeName = typeName[..paren].Trim();
            int typeCode = typeName switch
            {
                "INTEGER" or "INT" => 1,
                "REAL" => 2,
                "TEXT" => 3,
                "BLOB" => 4,
                "ANY" => 5,
                _ => 0
            };
            if (typeCode == 5 || typeCode == 0) continue;

            b.AddOp4Str(Opcode.TypeCheck, baseReg + ci, typeCode, 0,
                $"{table.Name}.{col.Name}");
        }
    }

    internal static void EmitCheckConstraints(
        TableInfo? table, int baseReg, string tableName,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (table == null) return;

        for (int ci = 0; ci < table.Columns.Count; ci++)
        {
            var col = table.Columns[ci];
            if (!col.NotNull || col.IsGenerated) continue;
            int okLabel = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, baseReg + ci, okLabel);
            b.AddOp4Str(Opcode.Halt, 1, 0, 0,
                $"NOT NULL constraint failed: {tableName}.{col.Name}");
            b.ResolveLabel(okLabel);
        }

        if (table.CheckExprs == null || table.CheckExprs.Count == 0) return;

        var checkCtx = new CompileContext
        {
            Builder = b,
            Schema = schema,
            RowBaseReg = baseReg,
            RowTable = table,
            RowTableName = tableName
        };
        checkCtx.Tables.Add((tableName, table, 0));

        foreach (var checkExpr in table.CheckExprs)
        {
            int condReg = checkCtx.AllocTemp();
            int okLabel = b.MakeLabel();

            ExprCompiler.Compile(checkExpr, condReg, checkCtx);

            b.AddOp2(Opcode.IsNull, condReg, okLabel);
            b.AddOp2(Opcode.If, condReg, okLabel);
            var cname = checkExpr.Alias != null ? $"{tableName}.{checkExpr.Alias}" : tableName;
            b.AddOp4Str(Opcode.Halt, 1, 0, 0, $"CHECK constraint failed: {cname}");
            b.ResolveLabel(okLabel);
        }
    }

    internal static void EmitForeignKeyInsertCheck(
        TableInfo? table, int baseReg, int startCursor,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (table == null || table.ForeignKeys == null || table.ForeignKeys.Count == 0)
            return;

        for (int fi = 0; fi < table.ForeignKeys.Count; fi++)
        {
            var fk = table.ForeignKeys[fi];
            var parent = schema.FindTable(fk.ParentTable, "main");
            if (parent == null) continue;
            int parentRoot = parent.RootPage > 0 ? parent.RootPage : 1;
            int fkCursor = startCursor + fi;
            b.AllocCursor(fkCursor + 1);
            b.AddOp3(Opcode.OpenRead, fkCursor, parentRoot, 0);

            int fkValReg = ctx.AllocTemp();
            int skipLabel = b.MakeLabel();
            int okLabel = b.MakeLabel();

            b.AddOp2(Opcode.SCopy, baseReg + fk.LocalColIndex, fkValReg);

            b.AddOp2(Opcode.IsNull, fkValReg, skipLabel);

            b.AddOp3(Opcode.Found, fkCursor, okLabel, fkValReg);

            if (fk.InitiallyDeferred)
            {
                b.AddOp2(Opcode.FkCounter, 0, 1);
            }
            else
            {
                b.AddOp4Str(Opcode.Halt, 1, 0, 0, "FOREIGN KEY constraint failed");
            }

            b.ResolveLabel(okLabel);
            b.ResolveLabel(skipLabel);
        }
    }

    internal static void EmitForeignKeyDeleteCheck(
        string tableName, int rowidReg,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        foreach (var childTable in schema.AllTables())
        {
            if (childTable.ForeignKeys == null) continue;
            foreach (var fk in childTable.ForeignKeys)
            {
                if (!string.Equals(fk.ParentTable, tableName, StringComparison.OrdinalIgnoreCase))
                    continue;

                int childRoot = childTable.RootPage > 0 ? childTable.RootPage : 1;
                int childCursor = ctx.AllocCursorNum();
                b.AllocCursor(childCursor + 1);

                switch (fk.OnDelete)
                {
                    case FkAction.Restrict:
                    case FkAction.NoAction:
                        {
                            b.AddOp3(Opcode.OpenRead, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int notMatchL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, notMatchL, rowidReg);
                            b.AddOp4Str(Opcode.Halt, 1, 0, 0, "FOREIGN KEY constraint failed");
                            b.ResolveLabel(notMatchL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.Cascade:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, skipL, rowidReg);
                            b.AddOp1(Opcode.Delete, childCursor);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.SetNull:
                    case FkAction.SetDefault:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int childFkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, childFkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, childFkReg, skipL, rowidReg);

                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int childRidReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, childRidReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.Null, 0, colBase + fk.LocalColIndex);
                            int childRecReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, childRecReg);
                            b.AddOp3(Opcode.Insert, childCursor, childRecReg, childRidReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                }
            }
        }
    }

    internal static void EmitForeignKeyUpdateCheck(
        string tableName, int oldRowidReg, int newRowidReg,
        CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        foreach (var childTable in schema.AllTables())
        {
            if (childTable.ForeignKeys == null) continue;
            foreach (var fk in childTable.ForeignKeys)
            {
                if (!string.Equals(fk.ParentTable, tableName, StringComparison.OrdinalIgnoreCase))
                    continue;

                int childRoot = childTable.RootPage > 0 ? childTable.RootPage : 1;
                int childCursor = ctx.AllocCursorNum();
                b.AllocCursor(childCursor + 1);

                switch (fk.OnUpdate)
                {
                    case FkAction.Restrict:
                    case FkAction.NoAction:
                        {
                            b.AddOp3(Opcode.OpenRead, childCursor, childRoot, 0);
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            b.AddOp4Str(Opcode.Halt, 1, 0, 0, "FOREIGN KEY constraint failed");
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.Cascade:
                        {

                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int ridReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, ridReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.SCopy, newRowidReg, colBase + fk.LocalColIndex);
                            int recReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, recReg);
                            b.AddOp3(Opcode.Insert, childCursor, recReg, ridReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }

                    case FkAction.SetNull:
                    case FkAction.SetDefault:
                        {
                            b.AddOp3(Opcode.OpenWrite, childCursor, childRoot, 0);
                            int nChildCols = childTable.Columns.Count;
                            int endLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, childCursor, endLabel);
                            int loopTop = b.Vdbe.NOp;
                            int cfkReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.Column, childCursor, fk.LocalColIndex, cfkReg);
                            int skipL = b.MakeLabel();
                            b.AddOp3(Opcode.Ne, cfkReg, skipL, oldRowidReg);
                            int colBase = ctx.AllocTemp(Math.Max(nChildCols, 1));
                            int ridReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.Rowid, childCursor, ridReg);
                            for (int ci = 0; ci < nChildCols; ci++)
                                b.AddOp3(Opcode.Column, childCursor, ci, colBase + ci);
                            b.AddOp2(Opcode.Null, 0, colBase + fk.LocalColIndex);
                            int recReg = ctx.AllocTemp();
                            b.AddOp3(Opcode.MakeRecord, colBase, nChildCols, recReg);
                            b.AddOp3(Opcode.Insert, childCursor, recReg, ridReg);
                            b.ResolveLabel(skipL);
                            b.AddOp2(Opcode.Next, childCursor, loopTop);
                            b.ResolveLabel(endLabel);
                            break;
                        }
                }
            }
        }
    }



    private static void EmitRTreeFilterIfNeeded(
        int cursor,
        Dictionary<int, (TableInfo ti, string alias)> rTreeCursors,
        Expr? where,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (!rTreeCursors.TryGetValue(cursor, out var entry)) return;
        var (ti, alias) = entry;
        var bounds = ExtractRTreeBounds(where, ti, alias);
        if (bounds.Count == 0) return;

        int numDims = ti.RTreeIndex?.NumDimensions ?? ((ti.Columns.Count - 1) / 2);
        if (numDims <= 0) return;

        int firstReg = ctx.AllocTemp(numDims * 2);
        for (int d = 0; d < numDims; d++)
        {
            double minVal = double.NegativeInfinity;
            double maxVal = double.PositiveInfinity;
            if (bounds.TryGetValue(d, out var bd))
            {
                if (bd.min.HasValue) minVal = bd.min.Value;
                if (bd.max.HasValue) maxVal = bd.max.Value;
            }
            b.AddOpReal(firstReg + d * 2, minVal);
            b.AddOpReal(firstReg + d * 2 + 1, maxVal);
        }
        b.AddOp3(Opcode.RTreeFilter, cursor, numDims, firstReg);
    }

    private static Dictionary<int, (double? min, double? max)> ExtractRTreeBounds(
        Expr? where, TableInfo ti, string alias)
    {
        var result = new Dictionary<int, (double? min, double? max)>();
        if (where == null || ti.Columns.Count < 3) return result;

        var terms = CollectWhereTerms(where);
        foreach (var term in terms)
        {
            string op = term.Op;
            if (op != "<" && op != "<=" && op != ">" && op != ">=" && op != "=") continue;
            if (term.TableAlias.Length > 0 && !string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                continue;

            var ve = term.ValueExpr;
            double? literal = null;
            if (ve != null)
            {
                if (ve.Kind == ExprKind.Lit_Int) literal = ve.IntVal;
                else if (ve.Kind == ExprKind.Lit_Float) literal = ve.FloatVal;
                else if (ve.Kind == ExprKind.Lit_String && double.TryParse(ve.StrVal,
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out double pd)) literal = pd;
            }
            if (literal == null) continue;

            int colIdx = ti.Columns.FindIndex(c => string.Equals(c.Name, term.ColName, StringComparison.OrdinalIgnoreCase));
            if (colIdx <= 0) continue;

            int dim = (colIdx - 1) / 2;
            int minOrMax = (colIdx - 1) % 2;
            if (!result.TryGetValue(dim, out var bd)) bd = (null, null);

            string effectiveOp = term.Reversed ? FlipOp(op) : op;
            double val = literal.Value;

            if (minOrMax == 0)
            {
                if (effectiveOp == ">=" || effectiveOp == ">") bd = (val, bd.max);
                else if (effectiveOp == "<=" || effectiveOp == "<") bd = (bd.min, val);
                else if (effectiveOp == "=") bd = (val, val);
            }
            else
            {
                if (effectiveOp == "<=" || effectiveOp == "<") bd = (bd.min, val);
                else if (effectiveOp == ">=" || effectiveOp == ">") bd = (val, bd.max);
                else if (effectiveOp == "=") bd = (val, val);
            }
            result[dim] = bd;
        }
        return result;
    }

    private static string FlipOp(string op) => QueryPlanningHelpers.FlipOp(op);
    internal static List<WhereTerm> CollectWhereTerms(Expr? where) => QueryPlanningHelpers.CollectWhereTerms(where);
    private static bool IsLiteralOrParam(Expr e) => QueryPlanningHelpers.IsLiteralOrParam(e);
    internal static bool IsIntegerPrimaryKey(ColumnInfo col) => QueryPlanningHelpers.IsIntegerPrimaryKey(col);
    private static bool ExprRefsOnlyOuterCursors(Expr? e, int innerCursor, CompileContext ctx) => QueryPlanningHelpers.ExprRefsOnlyOuterCursors(e, innerCursor, ctx);
    private static Expr? TryGetRowidJoinProbe(Expr? joinOn, int innerCursor, TableInfo? innerTable, CompileContext ctx) => QueryPlanningHelpers.TryGetRowidJoinProbe(joinOn, innerCursor, innerTable, ctx);




    private static IndexJoinProbe? TryGetIndexJoinProbe(
        Expr? joinOn, int innerCursor, TableInfo? innerTable,
        CompileContext ctx, DatabaseSchema schema)
    {
        if (joinOn == null) return null;
        if (innerTable == null) return null;
        if (innerTable.RootPage <= 0) return null;
        if (innerTable.IsFts5 || innerTable.IsRTree || innerTable.IsFts5Vocab) return null;

        var conjuncts = new List<Expr>();
        void Flatten(Expr e)
        {
            if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
                && e.Args != null && e.Args.Count == 2)
            {
                Flatten(e.Args[0]);
                Flatten(e.Args[1]);
            }
            else conjuncts.Add(e);
        }
        Flatten(joinOn);

        bool TryInnerCol(Expr e, out string? colName)
        {
            colName = null;
            if (e.Kind != ExprKind.Column) return false;
            var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
            if (cur != innerCursor) return false;
            if (ci == null) return false;
            if (IsIntegerPrimaryKey(ci)) return false;
            colName = ci.Name;
            return true;
        }

        // Build map of column name -> (conjunct index, outer expr) for all equality predicates
        var eqMap = new Dictionary<string, (int ConjunctIdx, Expr OuterExpr)>(StringComparer.OrdinalIgnoreCase);
        var usedConjuncts = new HashSet<int>();
        
        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            var cj = conjuncts[ci];
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;

            var L = cj.Args[0];
            var R = cj.Args[1];
            string? innerColName;
            Expr? outerExpr = null;
            if (TryInnerCol(L, out innerColName) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                outerExpr = R;
            else if (TryInnerCol(R, out innerColName) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                outerExpr = L;
            else
                continue;

            eqMap[innerColName!] = (ci, outerExpr);
        }

        if (eqMap.Count == 0) return null;

        // Try to find matching index (single or composite)
        IndexJoinProbe? bestProbe = null;
        int bestMatchCount = 0;
        
        foreach (var idx in schema.IndexesForTable(innerTable.Name))
        {
            if (idx.Columns.Count == 0) continue;
            if (idx.WhereExpr != null) continue;
            if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null) continue;
            
            // Try to match as many consecutive index columns as possible
            int matchCount = 0;
            var matchedConjuncts = new List<int>();
            var matchedExprs = new List<Expr>();
            
            for (int i = 0; i < idx.Columns.Count; i++)
            {
                if (eqMap.TryGetValue(idx.Columns[i], out var entry))
                {
                    var (conjIdx, outerExpr) = entry;
                    matchCount++;
                    matchedConjuncts.Add(conjIdx);
                    matchedExprs.Add(outerExpr);
                }
                else
                {
                    break;  // Stop matching at first unmatched column
                }
            }

            if (matchCount > 0 && matchCount > bestMatchCount)
            {
                // Build composite outer key expression if multiple columns matched
                Expr outerKeyExpr = matchedExprs[0];
                for (int i = 1; i < matchedExprs.Count; i++)
                {
                    outerKeyExpr = new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = ",",
                        Args = new List<Expr> { outerKeyExpr, matchedExprs[i] }
                    };
                }

                // Build residual condition from unmatched conjuncts
                Expr? residual = null;
                for (int rj = 0; rj < conjuncts.Count; rj++)
                {
                    if (!matchedConjuncts.Contains(rj))
                    {
                        var cc = conjuncts[rj];
                        residual = residual == null ? cc : new Expr
                        {
                            Kind = ExprKind.Binary,
                            Name = "AND",
                            Args = new List<Expr> { residual, cc }
                        };
                    }
                }

                bestProbe = new IndexJoinProbe 
                { 
                    IndexName = idx.Name, 
                    OuterKeyExpr = outerKeyExpr, 
                    Residual = residual 
                };
                bestMatchCount = matchCount;
            }
        }
        
        return bestProbe;
    }

    internal static QueryPlan SelectQueryPlan(
        List<WhereTerm> terms, string alias, TableInfo ti, DatabaseSchema schema)
    {
        var plan = new QueryPlan();
        plan.RemainingTerms.AddRange(terms);

        ColumnInfo? pkCol = null;
        foreach (var col in ti.Columns)
        {
            if (IsIntegerPrimaryKey(col)) { pkCol = col; break; }
        }

        if (pkCol != null)
        {
            WhereTerm? eqTerm = null;
            foreach (var t in terms)
            {
                if (string.Equals(t.ColName, pkCol.Name, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                    && t.Op == "=") { eqTerm = t; break; }
            }

            if (eqTerm != null)
            {
                plan.Type = QueryPlan.PlanType.RowidEquality;
                plan.EqualityTerm = eqTerm;
                plan.UsedTerms.Add(eqTerm.Value);
                plan.RemainingTerms.Remove(eqTerm.Value);
                return plan;
            }
        }

        foreach (var idx in schema.IndexesForTable(ti.Name))
        {
            if (idx.Columns.Count == 0) continue;
            if (idx.WhereExpr != null && !PartialIndexCompatible(idx.WhereExpr, terms, alias)) continue;
            string firstCol = idx.Columns[0];
            var firstExpr = idx.ColumnExprs.Count > 0 ? idx.ColumnExprs[0] : null;
            bool isExprIdx = firstExpr != null;
            string firstExprSql = isExprIdx ? StatementSerializer.ExprToSql(firstExpr).ToLowerInvariant() : "";

            WhereTerm? eqTerm = null;
            WhereTerm? lbTerm = null;
            WhereTerm? ubTerm = null;

            foreach (var t in terms)
            {
                bool colMatch = isExprIdx
                    ? t.ExprSql != null && string.Equals(t.ExprSql, firstExprSql, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(t.ColName, firstCol, StringComparison.OrdinalIgnoreCase);

                // Skip if: no column match OR (alias is specified AND doesn't match our table)
                if (!colMatch || (!string.IsNullOrEmpty(t.TableAlias) && !string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (t.Op == "=" && eqTerm == null) { eqTerm = t; }
                else if ((t.Op == ">=" || t.Op == ">") && lbTerm == null) { lbTerm = t; }
                else if ((t.Op == "<=" || t.Op == "<") && ubTerm == null) { ubTerm = t; }
            }

            if (eqTerm != null)
            {
                plan.Type = QueryPlan.PlanType.IndexEquality;
                plan.IndexName = idx.Name;
                plan.EqualityTerm = eqTerm;
                plan.UsedTerms.Add(eqTerm.Value);
                plan.RemainingTerms.Remove(eqTerm.Value);
                return plan;
            }

            if (lbTerm != null || ubTerm != null)
            {
                plan.Type = QueryPlan.PlanType.IndexRange;
                plan.IndexName = idx.Name;
                plan.LowerBound = lbTerm;
                plan.UpperBound = ubTerm;
                plan.LowerOp = lbTerm?.Op;
                plan.UpperOp = ubTerm?.Op;
                if (lbTerm != null) { plan.UsedTerms.Add(lbTerm.Value); plan.RemainingTerms.Remove(lbTerm.Value); }
                if (ubTerm != null) { plan.UsedTerms.Add(ubTerm.Value); plan.RemainingTerms.Remove(ubTerm.Value); }
                return plan;
            }
        }

        return plan;
    }

    private static bool PartialIndexCompatible(Expr whereExpr, List<WhereTerm> queryTerms, string alias)
    {
        if (whereExpr.Kind == ExprKind.Binary && whereExpr.Name == "AND" && whereExpr.Args?.Count == 2)
            return PartialIndexCompatible(whereExpr.Args[0], queryTerms, alias)
                && PartialIndexCompatible(whereExpr.Args[1], queryTerms, alias);

        if (whereExpr.Kind != ExprKind.Binary) return false;
        var op = whereExpr.Name;
        if (whereExpr.Args == null || whereExpr.Args.Count != 2) return false;

        var lhs = whereExpr.Args[0];
        var rhs = whereExpr.Args[1];

        if (lhs.Kind != ExprKind.Column) return false;
        var colName = lhs.Name ?? "";

        string? litVal = null;
        if (rhs.Kind == ExprKind.Lit_Int) litVal = rhs.IntVal.ToString();
        else if (rhs.Kind == ExprKind.Lit_String) litVal = rhs.StrVal;
        else if (rhs.Kind == ExprKind.Lit_Float) litVal = rhs.FloatVal.ToString();

        return queryTerms.Any(t =>
            string.Equals(t.ColName, colName, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
            && t.Op == op
            && (litVal == null || LiteralMatchesTerm(litVal, t.ValueExpr)));
    }

    private static bool LiteralMatchesTerm(string litVal, Expr termExpr)
    {
        if (termExpr.Kind == ExprKind.Lit_Int) return litVal == termExpr.IntVal.ToString();
        if (termExpr.Kind == ExprKind.Lit_String) return string.Equals(litVal, termExpr.StrVal, StringComparison.OrdinalIgnoreCase);
        if (termExpr.Kind == ExprKind.Lit_Float) return litVal == termExpr.FloatVal.ToString();
        return false;
    }

    private static Expr? BuildJoinCondExpr(FromItem fi)
    {
        Expr? result = fi.JoinOn;
        if (fi.JoinUsing != null)
        {
            foreach (var col in fi.JoinUsing)
            {
                var lhs = new Expr { Kind = ExprKind.Column, Name = col };
                var rhs = new Expr { Kind = ExprKind.Column, Name = col };
                var eq = new Expr { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { lhs, rhs } };
                result = result == null ? eq
                    : new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { result, eq } };
            }
        }
        return result;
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

    private static SatsaviStatement CompileExplain(ExplainStmt ex, DatabaseSchema schema)
    {
        var innerStmt = Compile(ex.Inner, schema);
        var innerVdbe = innerStmt.InternalVdbe;

        var vdbe = new VdbeType { ZSql = ex.QueryPlan ? "EXPLAIN QUERY PLAN" : "EXPLAIN" };
        var b = new VdbeBuilder(vdbe);

        if (ex.QueryPlan)
            EmitExplainQueryPlan(innerVdbe, b);
        else
            EmitExplainOpcodes(innerVdbe, b);

        b.FinalizeProgram();
        return new SatsaviDB.Vdbe.SatsaviStatement(vdbe);
    }

    private static void EmitExplainOpcodes(VdbeType inner, VdbeBuilder b)
    {
        b.SetNumCols(8);
        b.SetColName(0, 0, "addr");
        b.SetColName(0, 1, "opcode");
        b.SetColName(0, 2, "p1");
        b.SetColName(0, 3, "p2");
        b.SetColName(0, 4, "p3");
        b.SetColName(0, 5, "p4");
        b.SetColName(0, 6, "p5");
        b.SetColName(0, 7, "comment");

        int r = b.AllocReg(8);

        for (int i = 0; i < inner.NOp; i++)
        {
            var op = inner.AOp[i];
            string opName = op.Opcode.ToString();
            string p4Str = op.P4.Z ?? (op.P4Type == P4Type.Int64 ? op.P4.I64.ToString() : "");

            b.AddOp2(Opcode.Integer, i, r + 0);
            b.AddOp4Str(Opcode.String8, 0, r + 1, 0, opName);
            b.AddOp2(Opcode.Integer, op.P1, r + 2);
            b.AddOp2(Opcode.Integer, op.P2, r + 3);
            b.AddOp2(Opcode.Integer, op.P3, r + 4);
            b.AddOp4Str(Opcode.String8, 0, r + 5, 0, p4Str);
            b.AddOp2(Opcode.Integer, (int)op.P5, r + 6);
            b.AddOp4Str(Opcode.String8, 0, r + 7, 0, "");
            b.AddOp2(Opcode.ResultRow, r, 8);
        }

        b.AddOp0(Opcode.Halt);
    }

    private static void EmitExplainQueryPlan(VdbeType inner, VdbeBuilder b)
    {
        b.SetNumCols(4);
        b.SetColName(0, 0, "id");
        b.SetColName(0, 1, "parent");
        b.SetColName(0, 2, "notused");
        b.SetColName(0, 3, "detail");

        int r = b.AllocReg(4);
        int id = 0;

        for (int i = 0; i < inner.NOp; i++)
        {
            var op = inner.AOp[i];
            string? detail = null;

            switch (op.Opcode)
            {
                case Opcode.OpenRead:
                    detail = $"SCAN table (cursor {op.P1}, root page {op.P2})";
                    break;
                case Opcode.OpenWrite:
                    detail = $"SCAN table for update (cursor {op.P1}, root page {op.P2})";
                    break;
                case Opcode.OpenIndex:
                    detail = $"SEARCH using index {op.P4.Z ?? "?"} (cursor {op.P1})";
                    break;
                case Opcode.SeekGE:
                case Opcode.SeekGT:
                case Opcode.SeekLE:
                case Opcode.SeekLT:
                    detail = $"SEEK on cursor {op.P1} ({op.Opcode})";
                    break;
                case Opcode.Sort:
                case Opcode.SorterSort:
                    detail = "USE TEMP B-TREE FOR ORDER BY";
                    break;
            }

            if (detail != null)
            {
                id++;
                b.AddOp2(Opcode.Integer, id, r + 0);
                b.AddOp2(Opcode.Integer, 0, r + 1);
                b.AddOp2(Opcode.Integer, 0, r + 2);
                b.AddOp4Str(Opcode.String8, 0, r + 3, 0, detail);
                b.AddOp2(Opcode.ResultRow, r, 4);
            }
        }

        if (id == 0)
        {
            b.AddOp2(Opcode.Integer, 1, r + 0);
            b.AddOp2(Opcode.Integer, 0, r + 1);
            b.AddOp2(Opcode.Integer, 0, r + 2);
            b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "MATERIALIZE");
            b.AddOp2(Opcode.ResultRow, r, 4);
        }

        b.AddOp0(Opcode.Halt);
    }

    internal static string ReconstructCreateTableSql(CreateTableStmt ct)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE TABLE ");
        if (ct.IfNotExists) sb.Append("IF NOT EXISTS ");
        if (ct.Schema != null && ct.Schema != "main" && ct.Schema != "")
            sb.Append($"\"{EscapeIdent(ct.Schema)}\".");
        sb.Append($"\"{EscapeIdent(ct.Table)}\" (");

        bool first = true;
        foreach (var col in ct.Columns)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append($"\"{EscapeIdent(col.Name)}\"");
            if (col.TypeName != null) sb.Append($" {col.TypeName}");
            if (col.NotNull) sb.Append(" NOT NULL");
            if (col.PrimaryKey)
            {
                sb.Append(" PRIMARY KEY");
                if (col.Autoincrement) sb.Append(" AUTOINCREMENT");
            }
            if (col.Unique && !col.PrimaryKey) sb.Append(" UNIQUE");
        }

        foreach (var tc in ct.Constraints)
        {
            sb.Append(", ");
            switch (tc.Type)
            {
                case TableConstraint.Kind.PrimaryKey:
                    sb.Append("PRIMARY KEY (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append(')');
                    break;
                case TableConstraint.Kind.Unique:
                    sb.Append("UNIQUE (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append(')');
                    break;
                case TableConstraint.Kind.ForeignKey:
                    sb.Append("FOREIGN KEY (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append($") REFERENCES \"{EscapeIdent(tc.FkTable!)}\"");
                    if (tc.FkColumns != null && tc.FkColumns.Count > 0)
                    {
                        sb.Append(" (");
                        sb.Append(string.Join(", ", tc.FkColumns.Select(c => $"\"{EscapeIdent(c)}\"")));
                        sb.Append(')');
                    }
                    break;
            }
        }

        sb.Append(')');
        if (ct.WithoutRowId) sb.Append(" WITHOUT ROWID");
        if (ct.Strict) sb.Append(" STRICT");
        return sb.ToString();
    }

    private static string EscapeIdent(string name) => name.Replace("\"", "\"\"");

    internal static string ReplaceTableNameInSql(string sql, string oldName, string newName)
    {
        var result = System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?<![A-Za-z0-9_$""'`\[])(" + System.Text.RegularExpressions.Regex.Escape(oldName) + @")(?![A-Za-z0-9_$""'`\]])",
            newName,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return result;
    }

    internal static string ReconstructCreateIndexSql(CreateIndexStmt ci)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE ");
        if (ci.Unique) sb.Append("UNIQUE ");
        sb.Append("INDEX ");
        if (ci.IfNotExists) sb.Append("IF NOT EXISTS ");
        sb.Append($"\"{EscapeIdent(ci.Index)}\" ON \"{EscapeIdent(ci.Table)}\" (");
        bool first = true;
        foreach (var col in ci.Columns)
        {
            if (!first) sb.Append(", ");
            first = false;
            if (col.Expr != null && col.Expr.Kind != ExprKind.Column)
            {

                sb.Append(col.Expr.Name ?? "expr");
            }
            else
            {
                sb.Append($"\"{EscapeIdent(col.Expr?.Name ?? "")}\"");
            }
            if (col.Desc) sb.Append(" DESC");
        }
        sb.Append(')');
        return sb.ToString();
    }
    internal static int ResolveCompoundOrderByCol(Expr obExpr, List<ResultColumn> cols)
    {
        if (obExpr.Kind == ExprKind.Lit_Int)
            return (int)obExpr.IntVal - 1;
        if (obExpr.Kind == ExprKind.Column)
        {
            for (int ci = 0; ci < cols.Count; ci++)
            {
                var rc = cols[ci];
                if (rc.Alias != null && string.Equals(rc.Alias, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
                if (rc.Expression?.Kind == ExprKind.Column &&
                    string.Equals(rc.Expression.Name, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
            }
        }
        return -1;
    }
}
