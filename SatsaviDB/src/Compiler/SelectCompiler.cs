using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static class SelectCompiler
{
    public static SatsaviStatement Compile(Statement stmt, DatabaseSchema schema)
    {
        var vdbe = new VdbeType { ZSql = stmt.GetType().Name };
        var b = new VdbeBuilder(vdbe);

        switch (stmt)
        {
            case Select sel:
                CompileSelect(sel, b, schema);
                break;
            case InsertStmt ins:
                CompileInsert(ins, b, schema);
                break;
            case UpdateStmt upd:
                CompileUpdate(upd, b, schema);
                break;
            case DeleteStmt del:
                CompileDelete(del, b, schema);
                break;
            case CreateTableStmt ct:
                CompileCreateTable(ct, b, schema);
                break;
            case DropTableStmt dt:
                CompileDropTable(dt, b, schema);
                break;
            case CreateIndexStmt ci:
                CompileCreateIndex(ci, b, schema);
                break;
            case DropIndexStmt di:
                CompileDropIndex(di, b, schema);
                break;
            case BeginStmt beg:
                CompileBegin(beg, b);
                break;
            case CommitStmt:
                CompileCommit(b);
                break;
            case RollbackStmt rb:
                CompileRollback(rb, b);
                break;
            case SavepointStmt sp:
                CompileSavepoint(sp, b);
                break;
            case ReleaseStmt rel:
                CompileRelease(rel, b);
                break;
            case PragmaStmt pr:
                CompilePragma(pr, b, schema);
                break;
            case ExplainStmt ex:
                return CompileExplain(ex, schema);
            case AlterTableStmt alt:
                CompileAlterTable(alt, b, schema);
                break;
            case CreateTriggerStmt ct2:
                CompileCreateTrigger(ct2, b, schema);
                break;
            case DropTriggerStmt dt2:
                CompileDropTrigger(dt2, b, schema);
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
                CompileAnalyze(ana, b, schema);
                break;
            case ReindexStmt rei:
                CompileReindex(rei, b, schema);
                break;
            case CreateVirtualTableStmt cvt:
                CompileCreateVirtualTable(cvt, b, schema);
                break;
            default:
                b.AddOp0(Opcode.Halt);
                break;
        }

        b.FinalizeProgram();
        return new SatsaviStatement(vdbe);
    }

    private static readonly System.Collections.Generic.HashSet<string> _aggNames =
        new(System.StringComparer.OrdinalIgnoreCase)
        { "count", "sum", "total", "avg", "min", "max", "group_concat", "string_agg",
          "json_group_array", "json_group_object",
          "median", "percentile", "percentile_cont", "percentile_disc",
          "first", "last" };

    private static bool IsAggCall(Expr? e)
        => e != null && e.Kind == ExprKind.Function && e.Over == null && _aggNames.Contains(e.Name ?? "");

    private static bool ContainsAggCall(Expr? e)
    {
        if (e == null) return false;
        if (IsAggCall(e)) return true;
        if (e.Args != null) foreach (var a in e.Args) if (ContainsAggCall(a)) return true;
        return false;
    }

    private static void CollectAggCalls(Expr? expr, List<Expr> result)
    {
        if (expr == null) return;
        if (IsAggCall(expr)) { result.Add(expr); return; }
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                CollectAggCalls(arg, result);
    }

    private static void CompileSelect(Select sel, VdbeBuilder b, DatabaseSchema schema)
    {

        if (sel.Prior != null)
        {
            CompileCompound(sel, b, schema);
            return;
        }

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
                    var viewSelect = new Parser(table.ViewSql).ParseSelect();
                    var subTi = MakeSubSelectTableInfo(alias, viewSelect);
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
                    var ti = table ?? MakeStubTable(fromItem.TableName);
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

                var subTi = MakeSubSelectTableInfo(fromItem.Alias ?? "__sub", fromItem.SubSelect);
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
                var tvfTi = MakeTvfTableInfo(fromItem.FuncName, tvfAlias);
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


                var cteTi = MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);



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
            var namedWindows = new Dictionary<string, WindowSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (var (wname, wspec) in sel.WindowDefs)
                namedWindows[wname] = wspec;
            foreach (var re in resultExprs)
                ResolveWindowNames(re.Expression, namedWindows);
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

            var lagLeadArgExprs = new List<Expr>();
            var lagLeadSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);

            var aggWinFuncs = new List<(Expr expr, string name, int argDataCol)>();
            var aggWinArgExprs = new List<Expr>();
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

            // Flags already computed during loop #1 above; only the aggWinFuncs frame check is new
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
                ctx.WindowTotalRowsReg = wPartTotalRowsReg; // override; emitter uses this for N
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

            int sorterCursor = -1;
            int sortBase = -1;
            if (hasOrderBy)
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
                b.AddOp4(Opcode.SorterOpen, sorterCursor, nOrderBy, 0,
                         new P4Union { Ai = descFlags, P = collFlags }, P4Type.IntArray);
            }

            if (cursorMap.Count == 1 && ctx.Tables.Count >= 1)
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];
                var terms = CollectWhereTerms(sel.Where);
                var qplan = SelectQueryPlan(terms, tAlias, tInfo, schema);

                if (qplan.Type == QueryPlan.PlanType.RowidEquality)
                {

                    int rowidReg3 = ctx.AllocTemp();
                    ExprCompiler.Compile(qplan.EqualityTerm!.ValueExpr, rowidReg3, ctx);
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
                    if (skipLbl2 >= 0) b.ResolveLabel(skipLbl2);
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
                            ExprCompiler.Compile(qplan.EqualityTerm!.ValueExpr, keyReg3, ctx);
                            b.AddOp4Int(Opcode.SeekGE, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                        }
                        else
                        {

                            if (qplan.LowerBound != null)
                            {
                                ExprCompiler.Compile(qplan.LowerBound.ValueExpr, keyReg3, ctx);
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
                            ExprCompiler.Compile(qplan.UpperBound.ValueExpr, ubKeyReg, ctx);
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
                                if (skipLbl3 >= 0) b.ResolveLabel(skipLbl3);
                                b.ResolveLabel(idxSkipL);
                                b.AddOp2(Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                                b.ResolveLabel(limitHitLabel2);
                            }
                            else
                            {
                                if (skipLbl3 >= 0) b.ResolveLabel(skipLbl3);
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

                            if (skipLbl3 >= 0) b.ResolveLabel(skipLbl3);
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
                        b.AddOp4Str(Opcode.OpenIndex, idxProbeCursor[i], 0, 0, indexProbe[i]!.IndexName);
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
                        ExprCompiler.Compile(indexProbe[i]!.OuterKeyExpr, idxProbeKeyReg[i], ctx);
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
                    if (indexProbe[i]!.Residual != null)
                    {
                        int condRr = ctx.AllocTemp();
                        ExprCompiler.Compile(indexProbe[i]!.Residual!, condRr, ctx);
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

            if (hasOrderBy)
            {

                for (int k = 0; k < nOrderBy; k++)
                    ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);

                for (int k = 0; k < nCols; k++)
                    ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);

                b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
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

            b.AddOp1(Opcode.SorterSort, sorterCursor);

            int sortEndLabel = b.MakeLabel();

            int resultBase = ctx.AllocTemp(Math.Max(nCols, 1));
            int obDistSetReg = -1;
            int obDistKeyReg = -1;
            if (sel.Distinct)
            {
                obDistSetReg = ctx.AllocTemp();
                obDistKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, obDistSetReg);
            }

            b.AddOp2(Opcode.Rewind, sorterCursor, sortEndLabel);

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

            var aggInfoList = new List<(int ci, string fn, int na, bool star, int slot)>();
            var nonAggInfoList = new List<(int ci, int slot)>();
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
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.IndexName);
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
                            ExprCompiler.Compile(indexProbeA[i]!.OuterKeyExpr, idxProbeKeyRegA[i], ctx);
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
                        if (indexProbeA[i]!.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            ExprCompiler.Compile(indexProbeA[i]!.Residual!, cRr, ctx);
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
                        // Read pre-evaluated filter boolean from sorter data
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
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.IndexName);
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
                            ExprCompiler.Compile(indexProbeA[i]!.OuterKeyExpr, idxProbeKeyRegA[i], ctx);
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
                        if (indexProbeA[i]!.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            ExprCompiler.Compile(indexProbeA[i]!.Residual!, cRr, ctx);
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
                if (havSkip >= 0) b.ResolveLabel(havSkip);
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

    private static void CompileCompound(Select rightmost, VdbeBuilder b, DatabaseSchema schema)
    {

        var branches = new List<(Select Sel, CompoundOp Op)>();
        for (var cur = rightmost; cur != null; cur = cur.Prior)
            branches.Add((cur, cur.CompoundOp));
        branches.Reverse();

        int nCols = branches[0].Sel.Columns.Count;
        var orderBy = rightmost.OrderBy;
        var limitExpr = rightmost.Limit;
        var offsetExpr = rightmost.Offset;
        bool hasOrderBy = orderBy != null && orderBy.Count > 0;

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };

        const int outCsr = 0;
        int sortCsr = hasOrderBy ? 1 : -1;
        b.AllocCursor(hasOrderBy ? 2 : 1);
        b.AddOp2(Opcode.OpenEphemeral, outCsr, nCols);

        bool hasIntersectOrExcept = branches.Any(br =>
            br.Op == CompoundOp.Intersect || br.Op == CompoundOp.Except);




        var savedOrderBy = rightmost.OrderBy;
        var savedLimit   = rightmost.Limit;
        var savedOffset  = rightmost.Offset;
        rightmost.OrderBy = null;
        rightmost.Limit   = null;
        rightmost.Offset  = null;

        if (!hasIntersectOrExcept)
        {


            string firstSql = StatementSerializer.SelectBranchToSql(branches[0].Sel);
            b.AddOp4Str(Opcode.SubQueryEval, outCsr, 0, 0, firstSql);
            for (int i = 1; i < branches.Count; i++)
            {
                string branchSql = StatementSerializer.SelectBranchToSql(branches[i].Sel);
                int mode = branches[i].Op == CompoundOp.Union ? 7 : 0;
                b.AddOp4Str(Opcode.SubQueryEval, outCsr, mode, 0, branchSql);
            }
        }
        else
        {

            string firstSql = StatementSerializer.SelectBranchToSql(branches[0].Sel);
            b.AddOp4Str(Opcode.SubQueryEval, outCsr, 1, 0, firstSql);

            for (int i = 1; i < branches.Count; i++)
            {
                string branchSql = StatementSerializer.SelectBranchToSql(branches[i].Sel);
                int mode = branches[i].Op == CompoundOp.Intersect ? 5
                         : branches[i].Op == CompoundOp.Except    ? 6
                         : branches[i].Op == CompoundOp.Union     ? 7
                         : 0;
                b.AddOp4Str(Opcode.SubQueryEval, outCsr, mode, 0, branchSql);
            }
        }


        rightmost.OrderBy = savedOrderBy;
        rightmost.Limit   = savedLimit;
        rightmost.Offset  = savedOffset;


        int limitReg = -1, offsetReg = -1;
        if (limitExpr != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(limitExpr, limitReg, ctx);
        }
        if (offsetExpr != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(offsetExpr, offsetReg, ctx);
        }

        int haltLabel = b.MakeLabel();

        if (hasOrderBy)
        {
            int nOrderBy = orderBy!.Count;
            var descFlags = new int[nOrderBy];
            for (int k = 0; k < nOrderBy; k++)
                descFlags[k] = orderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, sortCsr, nOrderBy, 0,
                     new P4Union { Ai = descFlags }, P4Type.IntArray);


            int scanEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, outCsr, scanEnd);
            int scanTop = b.Vdbe.NOp;

            int sortBase = ctx.AllocTemp(nOrderBy + nCols);

            for (int k = 0; k < nCols; k++)
                b.AddOp3(Opcode.Column, outCsr, k, sortBase + nOrderBy + k);

            for (int k = 0; k < nOrderBy; k++)
            {
                int colIdx = ResolveCompoundOrderByCol(orderBy[k].Expr, branches[0].Sel.Columns);
                if (colIdx >= 0)
                    b.AddOp2(Opcode.SCopy, sortBase + nOrderBy + colIdx, sortBase + k);
                else
                    b.AddOp3(Opcode.Column, outCsr, Math.Min(k, nCols - 1), sortBase + k);
            }
            b.AddOp3(Opcode.SorterInsert, sortCsr, sortBase, nOrderBy + nCols);
            b.AddOp2(Opcode.Next, outCsr, scanTop);
            b.ResolveLabel(scanEnd);

            b.AddOp1(Opcode.SorterSort, sortCsr);
            b.AddOp2(Opcode.Rewind, sortCsr, haltLabel);
            int drainTop = b.Vdbe.NOp;

            int dataBase = ctx.AllocTemp(nCols);
            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                int skipRow = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipRow);
                b.ResolveLabel(dontSkip);
                b.AddOp3(Opcode.SorterData, sortCsr, dataBase, nCols);
                b.AddOp2(Opcode.ResultRow, dataBase, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                }
            }
            else
            {
                b.AddOp3(Opcode.SorterData, sortCsr, dataBase, nCols);
                b.AddOp2(Opcode.ResultRow, dataBase, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.AddOp2(Opcode.SorterNext, sortCsr, drainTop);
                    b.ResolveLabel(haltLabel);
                }
            }
        }
        else
        {

            b.AddOp2(Opcode.Rewind, outCsr, haltLabel);
            int loopTop = b.Vdbe.NOp;

            int baseReg = ctx.AllocTemp(nCols);
            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                int skipRow = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, skipRow);
                b.ResolveLabel(dontSkip);
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, outCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.ResolveLabel(skipRow);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                }
            }
            else
            {
                for (int i = 0; i < nCols; i++)
                    b.AddOp3(Opcode.Column, outCsr, i, baseReg + i);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                if (limitReg >= 0)
                {
                    int limHit = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHit);
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                    b.ResolveLabel(limHit);
                }
                else
                {
                    b.AddOp2(Opcode.Next, outCsr, loopTop);
                    b.ResolveLabel(haltLabel);
                }
            }
        }

        b.AddOp0(Opcode.Halt);

        b.SetNumCols(nCols);

        for (int i = 0; i < nCols; i++)
        {
            var rc = branches[0].Sel.Columns[i];
            string colName = rc.Alias ?? StatementSerializer.ExprToSql(rc.Expression);
            b.SetColName(i, 0, colName);
        }
    }

    private static int ResolveCompoundOrderByCol(Expr obExpr, List<ResultColumn> cols)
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

    private static void CompileInsert(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(ins.Table, ins.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true)
        {
            var ioTriggers = schema.TriggersForTable(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nViewCols = table.Columns.Count > 0 ? table.Columns.Count
                    : (ins.Columns?.Count > 0 ? ins.Columns.Count : ins.Values?.FirstOrDefault()?.Count ?? 0);
                if (ins.Values != null && ins.Values.Count > 0)
                {
                    foreach (var row in ins.Values)
                    {
                        int newReg = ctx2.AllocTemp(Math.Max(nViewCols, row.Count));
                        for (int ci = 0; ci < row.Count; ci++)
                            ExprCompiler.Compile(row[ci], newReg + ci, ctx2);
                        EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf, schema, b,
                            newRowBase: newReg, nCols: Math.Max(nViewCols, row.Count));
                    }
                }
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        if (table?.IsFts5 == true || table?.IsRTree == true)
            b.AddOp4Str(Opcode.OpenWrite, cursor, 0, 0, ins.Table);
        else
        {
            bool insIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (insIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{ins.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }

        var ctx = new CompileContext { Builder = b, Schema = schema };
        if (table != null) ctx.Tables.Add((ins.Table, table, cursor));

        if (ins.Ctes != null && ins.Ctes.Count > 0)
            SetupDmlCtes(ins.Ctes, ctx, b, schema, 200);

        var insIndexes = schema.IndexesForTable(ins.Table).ToList();
        const int insIdxBase = 100;
        for (int ii = 0; ii < insIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, insIdxBase + ii, 0, 0, insIndexes[ii].Name);

        void EmitIdxInserts(int baseReg, int nFullCols2, int rowidReg2)
        {
            for (int ii = 0; ii < insIndexes.Count; ii++)
            {
                var idx2 = insIndexes[ii];
                int nKeyCols = idx2.Columns.Count;
                int keyReg = ctx.AllocTemp(nKeyCols + 1);
                var exprCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = ins.Table };
                for (int ki = 0; ki < nKeyCols; ki++)
                {
                    var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                    if (colExpr != null)
                    {
                        ExprCompiler.Compile(colExpr, keyReg + ki, exprCtx);
                    }
                    else
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nFullCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx2, keyReg + ki);
                    }
                }
                b.AddOp2(Opcode.SCopy, rowidReg2, keyReg + nKeyCols);
                b.AddOp3(Opcode.IdxInsert, insIdxBase + ii, keyReg, nKeyCols);
            }
        }



        void EmitIdxConflictChecks(int baseReg, int nFullCols2, int skipLabel)
        {
            for (int ii = 0; ii < insIndexes.Count; ii++)
            {
                var idx2 = insIndexes[ii];
                if (!idx2.Unique) continue;
                int nKeyCols = idx2.Columns.Count;
                int keyReg = ctx.AllocTemp(nKeyCols);
                var exprCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = ins.Table };
                for (int ki = 0; ki < nKeyCols; ki++)
                {
                    var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                    if (colExpr != null)
                    {
                        ExprCompiler.Compile(colExpr, keyReg + ki, exprCtx);
                    }
                    else
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nFullCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx2, keyReg + ki);
                    }
                }
                b.AddOp4Int(Opcode.IdxConflict, insIdxBase + ii, skipLabel, keyReg, nKeyCols);
            }
        }

        if (ins.DefaultValues)
        {
            int nFullCols = table?.Columns.Count ?? 1;
            int baseReg = ctx.AllocTemp(nFullCols);
            int rowidReg = ctx.AllocTemp();
            int recReg = ctx.AllocTemp();
            b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);
            for (int ci = 0; ci < nFullCols; ci++)
            {
                var col = table?.Columns[ci];
                if (col?.DefaultExpr != null)
                    ExprCompiler.Compile(col.DefaultExpr, baseReg + ci, ctx);
                else
                    b.AddOp2(Opcode.Null, 0, baseReg + ci);
            }
            b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
            b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
        }
        else if (ins.Values != null)
        {

            int pkColIdx = -1;
            if (table != null)
            {
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    if (table.Columns[ci].PrimaryKey) { pkColIdx = ci; break; }
                if (pkColIdx < 0 && table.WithoutRowid && table.PkColumnIndex >= 0)
                    pkColIdx = table.PkColumnIndex;
            }

            foreach (var row in ins.Values)
            {

                int nFullCols = table?.Columns.Count ?? 0;
                if (nFullCols == 0) nFullCols = row.Count;

                int baseReg = ctx.AllocTemp(nFullCols);
                int rowidReg = ctx.AllocTemp();
                int recReg = ctx.AllocTemp();

                for (int ci = 0; ci < nFullCols; ci++)
                    b.AddOp2(Opcode.Null, 0, baseReg + ci);

                if (ins.Columns != null && table != null)
                {
                    for (int vi = 0; vi < Math.Min(ins.Columns.Count, row.Count); vi++)
                    {
                        int colIdx = table.ColumnIndex(ins.Columns[vi]);
                        if (colIdx >= 0)
                            ExprCompiler.Compile(row[vi], baseReg + colIdx, ctx);
                    }
                }
                else if (table != null)
                {

                    int userIdx = 0;
                    for (int ci = 0; ci < table.Columns.Count && userIdx < row.Count; ci++)
                    {
                        if (!table.Columns[ci].IsGenerated)
                        {
                            ExprCompiler.Compile(row[userIdx], baseReg + ci, ctx);
                            userIdx++;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < row.Count; i++)
                        ExprCompiler.Compile(row[i], baseReg + i, ctx);
                }

                if (table != null)
                {
                    var genCtx = new CompileContext
                    {
                        Builder = b,
                        Schema = schema,
                        RowBaseReg = baseReg,
                        RowTable = table,
                        RowTableName = ins.Table
                    };
                    genCtx.Tables.Add((ins.Table, table, cursor));

                    for (int ci = 0; ci < table.Columns.Count; ci++)
                    {
                        var col = table.Columns[ci];
                        if (col.DefaultExpr == null || col.IsGenerated) continue;
                        int skipDefault = b.AddOp2(Opcode.NotNull, baseReg + ci, 0);
                        ExprCompiler.Compile(col.DefaultExpr, baseReg + ci, genCtx);
                        b.JumpHere(skipDefault);
                    }

                    for (int ci = 0; ci < table.Columns.Count; ci++)
                    {
                        var col = table.Columns[ci];
                        if (col.IsGenerated && col.IsStored && col.GeneratedExpr != null)
                            ExprCompiler.Compile(col.GeneratedExpr, baseReg + ci, genCtx);
                    }
                }


                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, baseReg, b);

                bool usesPk = pkColIdx >= 0 && pkColIdx < nFullCols;
                if (usesPk)
                    b.AddOp2(Opcode.SCopy, baseReg + pkColIdx, rowidReg);
                else
                    b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);

                EmitCheckConstraints(table, baseReg, ins.Table, ctx, b, schema);

                EmitForeignKeyInsertCheck(table, baseReg, cursor + 1, ctx, b, schema);

                if ((ins.OnConflict == ConflictClause.Ignore || ins.UpsertDoNothing) && usesPk)
                {

                    int skipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.Found, cursor, skipLabel, rowidReg);

                    EmitIdxConflictChecks(baseReg, nFullCols, skipLabel);
                    EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.Before, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.After, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.ResolveLabel(skipLabel);
                }
                else if (ins.UpsertSetClauses != null && ins.UpsertSetClauses.Count > 0 && usesPk)
                {

                    int existsLabel = b.MakeLabel();
                    int afterLabel = b.MakeLabel();
                    int conflictSkip = ins.UpsertConflictWhere != null ? b.MakeLabel() : -1;
                    b.AddOp3(Opcode.Found, cursor, existsLabel, rowidReg);

                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    b.AddOp2(Opcode.Goto, 0, afterLabel);
                    b.ResolveLabel(existsLabel);

                    if (ins.UpsertConflictWhere != null)
                    {
                        int cwReg = ctx.AllocTemp();
                        ExprCompiler.Compile(ins.UpsertConflictWhere, cwReg, ctx);
                        b.AddOp2(Opcode.IfNot, cwReg, afterLabel);
                    }

                    var colList = table?.Columns ?? new System.Collections.Generic.List<ColumnInfo>();
                    int nAllCols = colList.Count > 0 ? colList.Count : nFullCols;
                    int updBase = ctx.AllocTemp(nAllCols);
                    int updRowid = ctx.AllocTemp();
                    int updRec = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursor, updRowid);

                    for (int ci = 0; ci < nAllCols; ci++)
                        b.AddOp3(Opcode.Column, cursor, ci, updBase + ci);

                    var colNameToIdx = new System.Collections.Generic.Dictionary<string, int>(
                        System.StringComparer.OrdinalIgnoreCase);
                    for (int ci = 0; ci < colList.Count; ci++)
                        colNameToIdx[colList[ci].Name] = ci;

                    var excludedCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = "excluded" };

                    if (ins.UpsertDoUpdateWhere != null)
                    {
                        int dwReg = excludedCtx.AllocTemp();
                        ExprCompiler.Compile(ins.UpsertDoUpdateWhere, dwReg, excludedCtx);
                        b.AddOp2(Opcode.IfNot, dwReg, afterLabel);
                    }

                    for (int si = 0; si < ins.UpsertSetClauses.Count; si++)
                    {
                        var (setCol, setExpr) = ins.UpsertSetClauses[si];
                        int colIdx = colNameToIdx.TryGetValue(setCol, out int ci2) ? ci2 : si;
                        ExprCompiler.Compile(setExpr, updBase + colIdx, excludedCtx);
                    }
                    b.AddOp3(Opcode.MakeRecord, updBase, nAllCols, updRec);
                    b.AddOp3(Opcode.Insert, cursor, updRec, updRowid);
                    EmitIdxInserts(updBase, nAllCols, updRowid);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, updBase, nAllCols, updRowid, table, ctx, b);
                    b.ResolveLabel(afterLabel);
                }
                else
                {

                    if (ins.OnConflict == ConflictClause.Replace && usesPk)
                    {
                        int ifNotFoundL = b.MakeLabel();
                        b.AddOp3(Opcode.NotFound, cursor, ifNotFoundL, rowidReg);
                        b.AddOp2(Opcode.Delete, cursor, 0);
                        b.ResolveLabel(ifNotFoundL);
                    }
                    else if (usesPk && table != null && !table.WithoutRowid
                        && IsIntegerPrimaryKey(table.Columns[pkColIdx]))
                    {
                        int noDupLabel = b.MakeLabel();
                        b.AddOp3(Opcode.NotFound, cursor, noDupLabel, rowidReg);
                        b.AddOp4Str(Opcode.Halt, 1, 0, 0,
                            $"UNIQUE constraint failed: {ins.Table}.{table.Columns[pkColIdx].Name}");
                        b.ResolveLabel(noDupLabel);
                    }

                    bool hasIgnoreSkip = false;
                    int ignoreSkipLabel = 0;
                    if ((ins.OnConflict == ConflictClause.Ignore || ins.UpsertDoNothing) && !usesPk)
                    {
                        hasIgnoreSkip = true;
                        ignoreSkipLabel = b.MakeLabel();
                        EmitIdxConflictChecks(baseReg, nFullCols, ignoreSkipLabel);
                    }

                    EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.Before, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.After, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    if (hasIgnoreSkip) b.ResolveLabel(ignoreSkipLabel);
                }
            }
        }
        else if (ins.SelectSource != null)
        {
            var sel = ins.SelectSource;
            int nextCursor = 1;
            var srcCursorMap = new List<(int cursor, int endLabel)>();
            var srcOpens = new List<(int cursor, int rootPage)>();
            
            var selCtx = new CompileContext { Builder = b, Schema = schema };
            selCtx.CteDefs = ctx.CteDefs;
            selCtx.CtePrefix = ctx.CtePrefix;

            foreach (var fi in sel.From)
            {
                if (fi.TableName != null)
                {
                    if (ctx.CteDefs.TryGetValue(fi.TableName, out var cteInfo))
                    {
                        selCtx.Tables.Add((fi.Alias ?? fi.TableName, cteInfo.ti, cteInfo.cursor));
                        int endLabel = b.MakeLabel();
                        srcCursorMap.Add((cteInfo.cursor, endLabel));
                    }
                    else
                    {
                        var srcTable = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                        int srcCursor = nextCursor++;
                        int srcRoot = srcTable?.RootPage > 0 ? srcTable.RootPage : 1;
                        var srcTi = srcTable ?? MakeStubTable(fi.TableName);
                        selCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCursor));
                        int endLabel = b.MakeLabel();
                        srcCursorMap.Add((srcCursor, endLabel));
                        srcOpens.Add((srcCursor, srcRoot));
                    }
                }
            }

            foreach (var (c, rp) in srcOpens)
                b.AddOp3(Opcode.OpenRead, c, rp, 0);

            var srcResultExprs = ExpandResultColumns(sel.Columns, selCtx);
            int nSrcCols = srcResultExprs.Count;
            int nFullCols = table?.Columns.Count ?? nSrcCols;
            if (nFullCols == 0) nFullCols = nSrcCols;

            int fullBaseReg = ctx.AllocTemp(Math.Max(nFullCols, 1));
            int rowidReg2 = ctx.AllocTemp();
            int recReg2 = ctx.AllocTemp();

            var colMap = new int[nSrcCols];
            if (ins.Columns != null && table != null)
            {
                for (int i = 0; i < nSrcCols; i++)
                    colMap[i] = i < ins.Columns.Count ? table.ColumnIndex(ins.Columns[i]) : i;
            }
            else
            {
                for (int i = 0; i < nSrcCols; i++) colMap[i] = i;
            }

            var srcLoopTops = new List<int>();
            for (int i = 0; i < srcCursorMap.Count; i++)
            {
                var (srcCursor, srcEndLabel) = srcCursorMap[i];
                b.AddOp2(Opcode.Rewind, srcCursor, srcEndLabel);
                srcLoopTops.Add(b.Vdbe.NOp);
            }

            int srcSkipLabel = b.MakeLabel();
            if (sel.Where != null)
            {
                int condReg2 = selCtx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg2, selCtx);
                b.AddOp2(Opcode.IfNot, condReg2, srcSkipLabel);
            }

            if (ins.Columns != null)
                for (int i = 0; i < nFullCols; i++)
                    b.AddOp2(Opcode.Null, 0, fullBaseReg + i);

            for (int i = 0; i < nSrcCols; i++)
            {
                int targetIdx = colMap[i];
                if (targetIdx < 0 || targetIdx >= nFullCols) targetIdx = i < nFullCols ? i : 0;
                ExprCompiler.Compile(srcResultExprs[i].Expression!, fullBaseReg + targetIdx, selCtx);
            }

            b.AddOp3(Opcode.MakeRecord, fullBaseReg, Math.Max(nFullCols, 1), recReg2);
            int selPkColIdx = -1;
            if (table != null)
            {
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    if (table.Columns[ci].PrimaryKey) { selPkColIdx = ci; break; }
                if (selPkColIdx < 0 && table.WithoutRowid && table.PkColumnIndex >= 0)
                    selPkColIdx = table.PkColumnIndex;
            }
            if (selPkColIdx >= 0 && selPkColIdx < nFullCols)
                b.AddOp2(Opcode.SCopy, fullBaseReg + selPkColIdx, rowidReg2);
            else
                b.AddOp3(Opcode.NewRowid, cursor, rowidReg2, 0);
            b.AddOp3(Opcode.Insert, cursor, recReg2, rowidReg2);

            b.ResolveLabel(srcSkipLabel);

            for (int i = srcCursorMap.Count - 1; i >= 0; i--)
            {
                var (srcCursor2, srcEndLabel2) = srcCursorMap[i];
                b.AddOp2(Opcode.Next, srcCursor2, srcLoopTops[i]);
                b.ResolveLabel(srcEndLabel2);
            }
        }

        b.AddOp0(Opcode.Halt);
        int nRetCols = ins.Returning != null ? ins.Returning.Count : 0;
        b.SetNumCols(nRetCols);
    }

    private static void CompileUpdate(UpdateStmt upd, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(upd.Table, upd.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true && !string.IsNullOrEmpty(table.ViewSql))
        {
            var ioTriggers = schema.TriggersForTable(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf,
                upd.Sets.Select(s => s.Col)).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nCols2 = table.Columns.Count > 0 ? table.Columns.Count : upd.Sets.Count;
                int viewCur = 50;
                b.AllocCursor(viewCur + 1);
                b.AddOp2(Opcode.OpenEphemeral, viewCur, 0);
                b.AddOp4Str(Opcode.SubQueryEval, viewCur, 0, 0, table.ViewSql);
                b.AddOp2(Opcode.Rewind, viewCur, b.MakeLabel());
                int viewLoopTop = b.Vdbe.NOp;
                int oldReg = ctx2.AllocTemp(nCols2);
                int newReg = ctx2.AllocTemp(nCols2);
                var updColToIdx = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx[table.Columns[ci].Name] = ci;
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp3(Opcode.Column, viewCur, ci, oldReg + ci);
                ctx2.Tables.Add((upd.Alias ?? upd.Table, table, viewCur));
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp2(Opcode.SCopy, oldReg + ci, newReg + ci);
                for (int si = 0; si < upd.Sets.Count; si++)
                {
                    ExprCompiler.Compile(upd.Sets[si].Val, newReg + si, ctx2);
                    if (updColToIdx.TryGetValue(upd.Sets[si].Col, out int ci2) && ci2 < nCols2)
                        b.AddOp2(Opcode.SCopy, newReg + si, newReg + ci2);
                }
                if (upd.Where != null)
                {
                    int condReg = ctx2.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx2);
                    int skipLbl = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLbl);
                    EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: upd.Sets.Select(s => s.Col));
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: upd.Sets.Select(s => s.Col));
                }
                b.AddOp2(Opcode.Next, viewCur, viewLoopTop);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        {
            bool updIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (updIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{upd.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }
        
        var updatedColSet = new HashSet<string>(
            upd.Sets.Select(s => s.Col), StringComparer.OrdinalIgnoreCase);
        var updIndexes = schema.IndexesForTable(upd.Table)
            .Where(idx => idx.ColumnExprs.Any(e => e != null) ||
                          idx.Columns.Any(c => updatedColSet.Contains(c)))
            .ToList();
        const int updIdxBase = 100;
        for (int ii = 0; ii < updIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, updIdxBase + ii, 0, 0, updIndexes[ii].Name);

        var ctx = new CompileContext { Builder = b, Schema = schema };
        var ti = table ?? MakeStubTable(upd.Table);
        ctx.Tables.Add((upd.Alias ?? upd.Table, ti, cursor));

        if (upd.Ctes != null && upd.Ctes.Count > 0)
            SetupDmlCtes(upd.Ctes, ctx, b, schema, 200);

        int fromCursorBase = 50;
        var fromActualCursors = new System.Collections.Generic.List<int>();
        if (upd.From != null && upd.From.Count > 0)
        {
            for (int fi = 0; fi < upd.From.Count; fi++)
            {
                var fromItem = upd.From[fi];
                if (fromItem.TableName == null) continue;
                if (ctx.CteDefs.TryGetValue(fromItem.TableName, out var cteDef))
                {
                    ctx.Tables.Add((fromItem.Alias ?? fromItem.TableName, cteDef.ti, cteDef.cursor));
                    fromActualCursors.Add(cteDef.cursor);
                    continue;
                }
                var fromTi = schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main") ?? MakeStubTable(fromItem.TableName);
                int fromRp = fromTi.RootPage > 0 ? fromTi.RootPage : 1;
                int fCur = fromCursorBase + fi;
                b.AddOp3(Opcode.OpenRead, fCur, fromRp, 0);
                ctx.Tables.Add((fromItem.Alias ?? fromItem.TableName, fromTi, fCur));
                fromActualCursors.Add(fCur);
            }
        }

        bool needsSort = upd.OrderBy != null && upd.OrderBy.Count > 0;
        int limitReg = -1;
        int limitCountReg = -1;
        if (upd.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(upd.Limit, limitReg, ctx);
            limitCountReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, limitCountReg);
        }

        if (needsSort)
        {

            int sorterCur = 200;
            int nSortKeys = upd.OrderBy!.Count;
            var updDescFlags = new int[nSortKeys];
            for (int k = 0; k < nSortKeys; k++)
                updDescFlags[k] = upd.OrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, sorterCur, nSortKeys, 0,
                     new P4Union { Ai = updDescFlags }, P4Type.IntArray);

            int endLabel1 = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursor, endLabel1);
            int scanTop = b.Vdbe.NOp;

            if (upd.Where != null)
            {
                int cReg = ctx.AllocTemp();
                ExprCompiler.Compile(upd.Where, cReg, ctx);
                int skipSorterInsert = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, cReg, skipSorterInsert);
                int sortKeyBase = ctx.AllocTemp(nSortKeys + 1);
                for (int ki = 0; ki < nSortKeys; ki++)
                    ExprCompiler.Compile(upd.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nSortKeys);
                b.AddOp3(Opcode.SorterInsert, sorterCur, sortKeyBase, nSortKeys + 1);
                b.ResolveLabel(skipSorterInsert);
            }
            else
            {
                int sortKeyBase = ctx.AllocTemp(nSortKeys + 1);
                for (int ki = 0; ki < nSortKeys; ki++)
                    ExprCompiler.Compile(upd.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nSortKeys);
                b.AddOp3(Opcode.SorterInsert, sorterCur, sortKeyBase, nSortKeys + 1);
            }
            b.AddOp2(Opcode.Next, cursor, scanTop);
            b.ResolveLabel(endLabel1);

            b.AddOp1(Opcode.SorterSort, sorterCur);
            int sortEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, sorterCur, sortEnd);
            int sortLoop = b.Vdbe.NOp;

            int rowidReg = ctx.AllocTemp();
            b.AddOp3(Opcode.SorterData, sorterCur, rowidReg, 1);
            b.AddOp3(Opcode.SeekRowid, cursor, sortEnd, rowidReg);

            if (limitReg >= 0)
            {
                b.AddOp3(Opcode.Ge, limitCountReg, sortEnd, limitReg);
                b.AddOp2(Opcode.AddImm, limitCountReg, 1);
            }

            int nCols2 = upd.Sets.Count > 0 ? upd.Sets.Count : 1;
            int nUpdCols2 = table?.Columns.Count ?? nCols2;
            int baseReg2 = ctx.AllocTemp(nCols2);
            int recReg2 = ctx.AllocTemp();
            for (int i = 0; i < upd.Sets.Count; i++)
                ExprCompiler.Compile(upd.Sets[i].Val, baseReg2 + i, ctx);

            int oldRowBase2 = ctx.AllocTemp(nUpdCols2);
            for (int ci = 0; ci < nUpdCols2; ci++)
                b.AddOp3(Opcode.Column, cursor, ci, oldRowBase2 + ci);
            int newRowBase2 = ctx.AllocTemp(nUpdCols2);
            for (int ci = 0; ci < nUpdCols2; ci++)
                b.AddOp2(Opcode.SCopy, oldRowBase2 + ci, newRowBase2 + ci);
            var updColToIdx2 = new System.Collections.Generic.Dictionary<string, int>(
                System.StringComparer.OrdinalIgnoreCase);
            if (table != null)
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx2[table.Columns[ci].Name] = ci;
            for (int si = 0; si < upd.Sets.Count; si++)
            {
                string setCol2 = upd.Sets[si].Col;
                int colIdx3 = updColToIdx2.TryGetValue(setCol2, out int found3) ? found3 : si;
                if (colIdx3 < nUpdCols2)
                    b.AddOp2(Opcode.SCopy, baseReg2 + si, newRowBase2 + colIdx3);
            }
            b.AddOp3(Opcode.MakeRecord, newRowBase2, nUpdCols2, recReg2);
                EmitCheckConstraints(table, newRowBase2, upd.Table, ctx, b, schema);
                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, newRowBase2, b);
                EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.Before, schema, b,
                    newRowBase: newRowBase2, nCols: nUpdCols2, oldRowBase: oldRowBase2,
                    updatedCols: upd.Sets.Select(s => s.Col));
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int oldKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, oldRowBase2 + colIdx2, oldKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, oldKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxDelete, updIdxBase + ii, oldKeyReg, nKeyCols);
                }
                b.AddOp3(Opcode.Insert, cursor, recReg2, rowidReg);
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int newKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, newRowBase2 + colIdx2, newKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, newKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxInsert, updIdxBase + ii, newKeyReg, nKeyCols);
                }
                EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                    newRowBase: newRowBase2, nCols: nUpdCols2, oldRowBase: oldRowBase2,
                    updatedCols: upd.Sets.Select(s => s.Col));

            if (upd.Returning != null && upd.Returning.Count > 0)
                EmitReturningFromRegs(upd.Returning, newRowBase2, nUpdCols2, rowidReg, table, ctx, b);

            b.AddOp2(Opcode.SorterNext, sorterCur, sortLoop);
            b.ResolveLabel(sortEnd);
        }
        else
        {

            int nUpdCols = table?.Columns.Count ?? (upd.Sets.Count > 0 ? upd.Sets.Count : 1);
            int nCols = upd.Sets.Count > 0 ? upd.Sets.Count : 1;
            int baseReg = ctx.AllocTemp(nCols);
            int rowidReg = ctx.AllocTemp();
            int recReg = ctx.AllocTemp();
            int oldRowBase = ctx.AllocTemp(nUpdCols);
            int newRowBase = ctx.AllocTemp(nUpdCols);
            var updColToIdx = new System.Collections.Generic.Dictionary<string, int>(
                System.StringComparer.OrdinalIgnoreCase);
            if (table != null)
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx[table.Columns[ci].Name] = ci;

            void EmitUpdateBody()
            {
                for (int ci = 0; ci < nUpdCols; ci++)
                    b.AddOp3(Opcode.Column, cursor, ci, oldRowBase + ci);
                b.AddOp2(Opcode.Rowid, cursor, rowidReg);
                for (int i = 0; i < upd.Sets.Count; i++)
                    ExprCompiler.Compile(upd.Sets[i].Val, baseReg + i, ctx);
                for (int ci = 0; ci < nUpdCols; ci++)
                    b.AddOp2(Opcode.SCopy, oldRowBase + ci, newRowBase + ci);
                for (int si = 0; si < upd.Sets.Count; si++)
                {
                    string setColU = upd.Sets[si].Col;
                    int colIdxU = updColToIdx.TryGetValue(setColU, out int foundU) ? foundU : si;
                    if (colIdxU < nUpdCols)
                        b.AddOp2(Opcode.SCopy, baseReg + si, newRowBase + colIdxU);
                }
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int oldKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, oldRowBase + colIdx2, oldKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, oldKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxDelete, updIdxBase + ii, oldKeyReg, nKeyCols);
                }
                b.AddOp3(Opcode.MakeRecord, newRowBase, nUpdCols, recReg);
                EmitCheckConstraints(table, newRowBase, upd.Table, ctx, b, schema);
                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, newRowBase, b);
                EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.Before, schema, b,
                    newRowBase: newRowBase, nCols: nUpdCols, oldRowBase: oldRowBase,
                    updatedCols: upd.Sets.Select(s => s.Col));
                b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int newKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    var exprCtx = new CompileContext(ctx) { RowBaseReg = newRowBase, RowTable = table, RowTableName = upd.Table };
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                        if (colExpr != null)
                            ExprCompiler.Compile(colExpr, newKeyReg + ki, exprCtx);
                        else
                        {
                            int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                            if (colIdx2 < 0 || colIdx2 >= nUpdCols) colIdx2 = 0;
                            b.AddOp2(Opcode.SCopy, newRowBase + colIdx2, newKeyReg + ki);
                        }
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, newKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxInsert, updIdxBase + ii, newKeyReg, nKeyCols);
                }
                EmitForeignKeyUpdateCheck(upd.Table, rowidReg, rowidReg, ctx, b, schema);
                EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                    newRowBase: newRowBase, nCols: nUpdCols, oldRowBase: oldRowBase,
                    updatedCols: upd.Sets.Select(s => s.Col));
                if (upd.Returning != null && upd.Returning.Count > 0)
                    EmitReturningFromRegs(upd.Returning, newRowBase, nUpdCols, rowidReg, table, ctx, b);
            }

            bool hasFrom = upd.From != null && upd.From.Count > 0;
            var updTerms = CollectWhereTerms(upd.Where);
            var updQPlan = (!hasFrom && upd.Where != null)
                ? SelectQueryPlan(updTerms, upd.Alias ?? upd.Table, table ?? MakeStubTable(upd.Table), schema)
                : new QueryPlan();

            if (updQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegU = ctx.AllocTemp();
                ExprCompiler.Compile(updQPlan.EqualityTerm!.ValueExpr, rowidRegU, ctx);
                int exitLU = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLU, rowidRegU);
                if (updQPlan.RemainingTerms.Count > 0 && upd.Where != null)
                {
                    int condRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condRegU, ctx);
                    b.AddOp2(Opcode.IfNot, condRegU, exitLU);
                }
                if (limitReg >= 0) { b.AddOp3(Opcode.Ge, limitCountReg, exitLU, limitReg); b.AddOp2(Opcode.AddImm, limitCountReg, 1); }
                EmitUpdateBody();
                b.ResolveLabel(exitLU);
            }
            else if ((updQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      updQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(updQPlan.IndexName!) != null)
            {

                const int seekIdxCsrU = 100;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrU, 0, 0, updQPlan.IndexName!);

                int keyRegU = ctx.AllocTemp();
                int exitLU2 = b.MakeLabel();

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(updQPlan.EqualityTerm!.ValueExpr, keyRegU, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrU, exitLU2, keyRegU, 1);
                }
                else
                {
                    if (updQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(updQPlan.LowerBound.ValueExpr, keyRegU, ctx);
                        var seekOpU = updQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpU, seekIdxCsrU, exitLU2, keyRegU, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrU, exitLU2);
                }

                int loopTopU = b.Vdbe.NOp;

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrU, exitLU2, keyRegU, 1);
                else if (updQPlan.UpperBound != null)
                {
                    int ubRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(updQPlan.UpperBound.ValueExpr, ubRegU, ctx);
                    var stopOpU = updQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpU, seekIdxCsrU, exitLU2, ubRegU, 1);
                }

                int idxRowRegU = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, seekIdxCsrU, idxRowRegU);
                int skipLU = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, skipLU, idxRowRegU);

                if (upd.Where != null && updQPlan.RemainingTerms.Count > 0)
                {
                    int condRegU2 = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condRegU2, ctx);
                    b.AddOp2(Opcode.IfNot, condRegU2, skipLU);
                }
                if (limitReg >= 0) { b.AddOp3(Opcode.Ge, limitCountReg, exitLU2, limitReg); b.AddOp2(Opcode.AddImm, limitCountReg, 1); }

                EmitUpdateBody();

                b.ResolveLabel(skipLU);
                b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                b.ResolveLabel(exitLU2);
            }
            else
            {

                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;

                var fromLoopTops = new System.Collections.Generic.List<int>();
                var fromEndLabels = new System.Collections.Generic.List<int>();
                if (upd.From != null && upd.From.Count > 0)
                {
                    for (int fi = 0; fi < fromActualCursors.Count; fi++)
                    {
                        int fCur2 = fromActualCursors[fi];
                        int fEnd = b.MakeLabel();
                        fromEndLabels.Add(fEnd);
                        b.AddOp2(Opcode.Rewind, fCur2, fEnd);
                        fromLoopTops.Add(b.Vdbe.NOp);
                    }
                }

                int skipLabel = -1;
                if (upd.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx);
                    skipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                if (limitReg >= 0)
                {
                    int doneLabel = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, limitCountReg, doneLabel, limitReg);
                    b.AddOp2(Opcode.AddImm, limitCountReg, 1);
                }

                EmitUpdateBody();

                if (upd.Where != null) b.ResolveLabel(skipLabel);

                for (int fi = fromActualCursors.Count - 1; fi >= 0; fi--)
                {
                    b.AddOp2(Opcode.Next, fromActualCursors[fi], fromLoopTops[fi]);
                    b.ResolveLabel(fromEndLabels[fi]);
                }

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);
            }
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(upd.Returning != null ? upd.Returning.Count : 0);
    }

    private static void CompileDelete(DeleteStmt del, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(del.Table, del.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true && !string.IsNullOrEmpty(table.ViewSql))
        {
            var ioTriggers = schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nCols2 = table.Columns.Count > 0 ? table.Columns.Count : 1;
                int viewCur = 50;
                b.AllocCursor(viewCur + 1);
                b.AddOp2(Opcode.OpenEphemeral, viewCur, 0);
                b.AddOp4Str(Opcode.SubQueryEval, viewCur, 0, 0, table.ViewSql);
                int viewEnd = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, viewCur, viewEnd);
                int viewLoopTop = b.Vdbe.NOp;
                int oldReg = ctx2.AllocTemp(nCols2);
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp3(Opcode.Column, viewCur, ci, oldReg + ci);
                ctx2.Tables.Add((del.Table, table, viewCur));
                if (del.Where != null)
                {
                    int condReg = ctx2.AllocTemp();
                    ExprCompiler.Compile(del.Where, condReg, ctx2);
                    int skipLbl = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLbl);
                    EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf, schema, b,
                        oldRowBase: oldReg, nCols: nCols2);
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf, schema, b,
                        oldRowBase: oldReg, nCols: nCols2);
                }
                b.AddOp2(Opcode.Next, viewCur, viewLoopTop);
                b.ResolveLabel(viewEnd);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        if (table?.IsFts5 == true || table?.IsRTree == true)
            b.AddOp4Str(Opcode.OpenWrite, cursor, 0, 0, del.Table);
        else
        {
            bool delIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (delIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{del.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }

        var ctx = new CompileContext { Builder = b, Schema = schema };
        var ti = table ?? MakeStubTable(del.Table);
        ctx.Tables.Add((del.Table, ti, cursor));

        if (del.Ctes != null && del.Ctes.Count > 0)
            SetupDmlCtes(del.Ctes, ctx, b, schema, 200);

        var delIndexes = schema.IndexesForTable(del.Table).ToList();
        const int delIdxBase = 100;
        for (int ii = 0; ii < delIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, delIdxBase + ii, 0, 0, delIndexes[ii].Name);

        bool delNeedsSort = del.OrderBy != null && del.OrderBy.Count > 0;
        int delLimitReg = -1;
        int delLimitCountReg = -1;
        if (del.Limit != null)
        {
            delLimitReg = ctx.AllocTemp();
            ExprCompiler.Compile(del.Limit, delLimitReg, ctx);
            delLimitCountReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, delLimitCountReg);
        }

        void EmitDeleteRow(int rowCursor)
        {
            if (del.Returning != null && del.Returning.Count > 0)
            {
                int nFullCols2 = table?.Columns.Count ?? 1;
                int colsBase2 = ctx.AllocTemp(Math.Max(nFullCols2, 1));
                int ridReg3 = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, rowCursor, ridReg3);
                for (int ci2 = 0; ci2 < nFullCols2; ci2++)
                    b.AddOp3(Opcode.Column, rowCursor, ci2, colsBase2 + ci2);
                EmitReturningFromRegs(del.Returning, colsBase2, nFullCols2, ridReg3, table, ctx, b);
            }

            int nOldCols = table?.Columns.Count ?? 1;
            int delOldBase = ctx.AllocTemp(nOldCols);
            for (int ci2 = 0; ci2 < nOldCols; ci2++)
                b.AddOp3(Opcode.Column, rowCursor, ci2, delOldBase + ci2);
            int rowidForFk2 = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, rowCursor, rowidForFk2);
            EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.Before, schema, b,
                oldRowBase: delOldBase, nCols: nOldCols);
            EmitForeignKeyDeleteCheck(del.Table, rowidForFk2, ctx, b, schema);
            if (delIndexes.Count > 0)
            {
                int nAllCols2 = table?.Columns.Count ?? 1;
                int delColsBase2 = ctx.AllocTemp(Math.Max(nAllCols2, 1));
                int delRowid2 = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, rowCursor, delRowid2);
                for (int ci2 = 0; ci2 < nAllCols2; ci2++)
                    b.AddOp3(Opcode.Column, rowCursor, ci2, delColsBase2 + ci2);
                for (int ii2 = 0; ii2 < delIndexes.Count; ii2++)
                {
                    var didx2 = delIndexes[ii2];
                    int nKeyCols2 = didx2.Columns.Count;
                    int keyReg2 = ctx.AllocTemp(nKeyCols2 + 1);
                    for (int ki2 = 0; ki2 < nKeyCols2; ki2++)
                    {
                        int colIdx3 = ki2 < didx2.ColumnIndexes.Count ? didx2.ColumnIndexes[ki2] : ki2;
                        if (colIdx3 < 0 || colIdx3 >= nAllCols2) colIdx3 = 0;
                        b.AddOp2(Opcode.SCopy, delColsBase2 + colIdx3, keyReg2 + ki2);
                    }
                    b.AddOp2(Opcode.SCopy, delRowid2, keyReg2 + nKeyCols2);
                    b.AddOp3(Opcode.IdxDelete, delIdxBase + ii2, keyReg2, nKeyCols2);
                }
            }
            b.AddOp1(Opcode.Delete, rowCursor);
            EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.After, schema, b,
                oldRowBase: delOldBase, nCols: nOldCols);
        }

        if (delNeedsSort)
        {
            int delSorterCur = 201;
            int nDelSortKeys = del.OrderBy!.Count;
            var delDescFlags = new int[nDelSortKeys];
            for (int k = 0; k < nDelSortKeys; k++)
                delDescFlags[k] = del.OrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, delSorterCur, nDelSortKeys, 0,
                     new P4Union { Ai = delDescFlags }, P4Type.IntArray);

            int scanEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursor, scanEnd);
            int scanTop = b.Vdbe.NOp;

            if (del.Where != null)
            {
                int cReg = ctx.AllocTemp();
                ExprCompiler.Compile(del.Where, cReg, ctx);
                int skipSorterLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, cReg, skipSorterLabel);
                int sortKeyBase = ctx.AllocTemp(nDelSortKeys + 1);
                for (int ki = 0; ki < nDelSortKeys; ki++)
                    ExprCompiler.Compile(del.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nDelSortKeys);
                b.AddOp3(Opcode.SorterInsert, delSorterCur, sortKeyBase, nDelSortKeys + 1);
                b.ResolveLabel(skipSorterLabel);
            }
            else
            {
                int sortKeyBase = ctx.AllocTemp(nDelSortKeys + 1);
                for (int ki = 0; ki < nDelSortKeys; ki++)
                    ExprCompiler.Compile(del.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nDelSortKeys);
                b.AddOp3(Opcode.SorterInsert, delSorterCur, sortKeyBase, nDelSortKeys + 1);
            }
            b.AddOp2(Opcode.Next, cursor, scanTop);
            b.ResolveLabel(scanEnd);

            b.AddOp1(Opcode.SorterSort, delSorterCur);
            int sortEndLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, delSorterCur, sortEndLabel);
            int sortLoopTop = b.Vdbe.NOp;

            if (delLimitReg >= 0)
            {
                b.AddOp3(Opcode.Ge, delLimitCountReg, sortEndLabel, delLimitReg);
                b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
            }

            int delRid = ctx.AllocTemp();
            b.AddOp3(Opcode.SorterData, delSorterCur, delRid, 1);
            b.AddOp3(Opcode.SeekRowid, cursor, sortEndLabel, delRid);
            EmitDeleteRow(cursor);

            b.AddOp2(Opcode.SorterNext, delSorterCur, sortLoopTop);
            b.ResolveLabel(sortEndLabel);
        }
        else
        {

            var delTerms2 = CollectWhereTerms(del.Where);
            var delQPlan = del.Where != null
                ? SelectQueryPlan(delTerms2, del.Table, table ?? MakeStubTable(del.Table), schema)
                : new QueryPlan();

            if (delQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegD = ctx.AllocTemp();
                ExprCompiler.Compile(delQPlan.EqualityTerm!.ValueExpr, rowidRegD, ctx);
                int exitLD = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLD, rowidRegD);
                if (delQPlan.RemainingTerms.Count > 0 && del.Where != null)
                {
                    int condRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD, exitLD);
                }
                if (delLimitReg >= 0) { b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD, delLimitReg); b.AddOp2(Opcode.AddImm, delLimitCountReg, 1); }
                EmitDeleteRow(cursor);
                b.ResolveLabel(exitLD);
            }
            else if ((delQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      delQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(delQPlan.IndexName!) != null)
            {

                int seekIdxCsrD = delIdxBase + delIndexes.Count;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrD, 0, 0, delQPlan.IndexName!);

                int keyRegD = ctx.AllocTemp();
                int exitLD2 = b.MakeLabel();

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(delQPlan.EqualityTerm!.ValueExpr, keyRegD, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrD, exitLD2, keyRegD, 1);
                }
                else
                {
                    if (delQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(delQPlan.LowerBound.ValueExpr, keyRegD, ctx);
                        var seekOpD = delQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpD, seekIdxCsrD, exitLD2, keyRegD, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrD, exitLD2);
                }

                int loopTopD = b.Vdbe.NOp;

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrD, exitLD2, keyRegD, 1);
                else if (delQPlan.UpperBound != null)
                {
                    int ubRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(delQPlan.UpperBound.ValueExpr, ubRegD, ctx);
                    var stopOpD = delQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpD, seekIdxCsrD, exitLD2, ubRegD, 1);
                }

                int idxRowRegD = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, seekIdxCsrD, idxRowRegD);
                int skipLD = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, skipLD, idxRowRegD);

                if (del.Where != null && delQPlan.RemainingTerms.Count > 0)
                {
                    int condRegD2 = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD2, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD2, skipLD);
                }

                if (delLimitReg >= 0) { b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD2, delLimitReg); b.AddOp2(Opcode.AddImm, delLimitCountReg, 1); }

                EmitDeleteRow(cursor);

                b.ResolveLabel(skipLD);
                b.AddOp2(Opcode.Next, seekIdxCsrD, loopTopD);
                b.ResolveLabel(exitLD2);
            }
            else
            {

                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;

                int skipLabel = -1;
                if (del.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condReg, ctx);
                    skipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                if (delLimitReg >= 0)
                {
                    b.AddOp3(Opcode.Ge, delLimitCountReg, endLabel, delLimitReg);
                    b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
                }

                EmitDeleteRow(cursor);

                if (del.Where != null) b.ResolveLabel(skipLabel);

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);
            }
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(del.Returning != null ? del.Returning.Count : 0);
    }

    private static void CompileCreateTable(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (!ct.IfNotExists || schema.FindTable(ct.Table, ct.Schema ?? "main") == null)
        {

            var ti = new TableInfo { Name = ct.Table, Schema = ct.Schema ?? "main", IsView = ct.IsView };

            if (ct.IsView && ct.AsSelect != null)
                ti.ViewSql = StatementSerializer.SelectToSql(ct.AsSelect);

            if (ct.AsSelect != null && ct.Columns.Count == 0)
            {
                int colIdx = 0;
                foreach (var rc in ct.AsSelect.Columns)
                {
                    if (rc.IsStar || rc.Expression?.Kind == ExprKind.Star)
                    {
                        foreach (var fi in ct.AsSelect.From)
                        {
                            if (fi.TableName != null)
                            {
                                var srcTbl = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                                if (srcTbl != null)
                                {
                                    foreach (var srcCol in srcTbl.Columns)
                                    {
                                        ti.Columns.Add(new ColumnInfo
                                        {
                                            Name = srcCol.Name,
                                            TypeName = srcCol.TypeName,
                                            Index = colIdx++
                                        });
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        string colName = rc.Alias ?? (rc.Expression?.Name) ?? $"col{colIdx}";
                        ti.Columns.Add(new ColumnInfo { Name = colName, Index = colIdx++ });
                    }
                }
            }

            for (int i = 0; i < ct.Columns.Count; i++)
            {
                var cd = ct.Columns[i];
                ti.Columns.Add(new ColumnInfo
                {
                    Name = cd.Name,
                    TypeName = cd.TypeName,
                    Index = i,
                    NotNull = cd.NotNull,
                    PrimaryKey = cd.PrimaryKey,
                    Collation = cd.Collation,
                    GeneratedExpr = cd.GeneratedExpr,
                    IsStored = cd.IsStored,
                    IsGenerated = cd.IsGenerated,
                    DefaultExpr = cd.DefaultExpr,
                });
            }
            bool isNonMainSchema = !string.IsNullOrEmpty(ct.Schema) &&
                                   !string.Equals(ct.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (isNonMainSchema)
                schema.AddTableWithSchema(ti, ct.Schema!);
            else
                schema.AddTable(ti);
            ti.IsStrict = ct.Strict;

            if (ct.Strict)
            {
                static bool IsStrictType(string? typeName)
                {
                    if (typeName == null) return false;
                    string t = typeName.ToUpperInvariant().Trim();
                    int p = t.IndexOf('('); if (p >= 0) t = t[..p].Trim();
                    return t is "INT" or "INTEGER" or "REAL" or "TEXT" or "BLOB" or "ANY";
                }
                foreach (var cd in ct.Columns)
                {
                    if (cd.IsGenerated) continue;
                    if (!IsStrictType(cd.TypeName))
                        throw new SatsaviException(
                            $"unknown datatype for {ti.Name}.{cd.Name}: \"{cd.TypeName ?? ""}\"");
                }
            }

            if (ti.WithoutRowid)
            {
                for (int i2 = 0; i2 < ti.Columns.Count; i2++)
                    if (ti.Columns[i2].PrimaryKey) { ti.PkColumnIndex = i2; break; }

                if (ti.PkColumnIndex < 0)
                    foreach (var tc in ct.Constraints)
                        if (tc.Type == TableConstraint.Kind.PrimaryKey && tc.Columns.Count > 0)
                        {
                            ti.PkColumnIndex = ti.ColumnIndex(tc.Columns[0]);
                            break;
                        }
            }

            foreach (var cd in ct.Columns)
                if (cd.CheckExpr != null) ti.CheckExprs.Add(cd.CheckExpr);
            foreach (var tc2 in ct.Constraints)
                if (tc2.Type == TableConstraint.Kind.Check && tc2.CheckExpr != null)
                    ti.CheckExprs.Add(tc2.CheckExpr);

            foreach (var cd in ct.Columns)
            {
                if (cd.FkTable != null)
                {
                    int localIdx = ti.ColumnIndex(cd.Name);
                    ti.ForeignKeys.Add(new ForeignKeyInfo
                    {
                        LocalColIndex = localIdx,
                        ParentTable = cd.FkTable,
                        ParentColName = cd.FkColumn,
                        OnDelete = cd.FkOnDelete,
                        OnUpdate = cd.FkOnUpdate,
                        Deferrable = cd.FkDeferrable,
                        InitiallyDeferred = cd.FkInitiallyDeferred,
                    });
                }
            }
            foreach (var tc2 in ct.Constraints)
            {
                if (tc2.Type == TableConstraint.Kind.ForeignKey && tc2.FkTable != null)
                {
                    for (int i2 = 0; i2 < tc2.Columns.Count; i2++)
                    {
                        int localIdx = ti.ColumnIndex(tc2.Columns[i2]);
                        ti.ForeignKeys.Add(new ForeignKeyInfo
                        {
                            LocalColIndex = localIdx,
                            ParentTable = tc2.FkTable,
                            ParentColName = tc2.FkColumns != null && i2 < tc2.FkColumns.Count ? tc2.FkColumns[i2] : null,
                            OnDelete = tc2.FkOnDelete,
                            OnUpdate = tc2.FkOnUpdate,
                            Deferrable = tc2.FkDeferrable,
                            InitiallyDeferred = tc2.FkInitiallyDeferred,
                        });
                    }
                }
            }

            foreach (var cd in ct.Columns)
            {
                if (cd.Unique && !cd.PrimaryKey)
                {
                    var idx = new IndexInfo
                    {
                        Name = $"satsavi_autoindex_{ct.Table}_{cd.Name}",
                        TableName = ct.Table,
                        Unique = true,
                    };
                    idx.Columns.Add(cd.Name);
                    int colIdx = ti.ColumnIndex(cd.Name);
                    idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
                    idx.Descending.Add(false);
                    idx.ColumnExprs.Add(null);
                    schema.AddIndex(idx);
                }
            }
            foreach (var tc in ct.Constraints)
            {
                if (tc.Type == TableConstraint.Kind.Unique && tc.Columns.Count > 0)
                {
                    var idx = new IndexInfo
                    {
                        Name = $"satsavi_autoindex_{ct.Table}_{string.Join("_", tc.Columns)}",
                        TableName = ct.Table,
                        Unique = true,
                    };
                    foreach (var cn in tc.Columns)
                    {
                        idx.Columns.Add(cn);
                        int colIdx = ti.ColumnIndex(cn);
                        idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
                        idx.Descending.Add(false);
                        idx.ColumnExprs.Add(null);
                    }
                    schema.AddIndex(idx);
                }
            }



            int baseReg = b.AllocReg(5);
            int rootReg = baseReg + 3;

            string createBtreeTag = isNonMainSchema ? $"{ct.Schema}.{ct.Table}" : ct.Table;
            string satsaviMasterTag = isNonMainSchema ? $"{ct.Schema}.satsavi_master" : "satsavi_master";

            b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, createBtreeTag);


            string sqlText = ct.OriginalSql ?? ReconstructCreateTableSql(ct);
            int recReg    = b.AllocReg(1);
            int rowidReg  = b.AllocReg(1);

            b.AddOp4Str(Opcode.String8, 0, baseReg,     0, ct.IsView ? "view" : "table");
            b.AddOp4Str(Opcode.String8, 0, baseReg + 1, 0, ct.Table);
            b.AddOp4Str(Opcode.String8, 0, baseReg + 2, 0, ct.Table);

            b.AddOp4Str(Opcode.String8, 0, baseReg + 4, 0, sqlText);

            b.AddOp4Str(Opcode.OpenWrite, 0, 1, 0, satsaviMasterTag);
            b.AddOp3(Opcode.NewRowid,  0, rowidReg, 0);
            b.AddOp3(Opcode.MakeRecord, baseReg, 5, recReg);
            b.AddOp3(Opcode.Insert,    0, recReg, rowidReg);
            b.AddOp1(Opcode.Close,     0);

            if (!ct.IsView && ct.AsSelect != null)
            {
                var ctasCtx = new CompileContext { Builder = b, Schema = schema };
                int tgtCursor = ctasCtx.NextCursor++;
                var tgtTable = schema.FindTable(ct.Table, ct.Schema ?? "main")!;
                b.AllocCursor(Math.Max(ctasCtx.NextCursor + ct.AsSelect.From.Count + 2, 4));
                b.AddOp4Str(Opcode.OpenWrite, tgtCursor, 0, 0, ct.Table);

                int nextSrcCursor = ctasCtx.NextCursor;
                var srcLoopEndLabels = new List<(int cursor, int endLabel)>();
                foreach (var fi in ct.AsSelect.From)
                {
                    if (fi.TableName != null)
                    {
                        var srcTable = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                        int srcCursor = nextSrcCursor++;
                        int srcRoot = srcTable?.RootPage > 0 ? srcTable.RootPage : 1;
                        var srcTi = srcTable ?? MakeStubTable(fi.TableName);
                        ctasCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCursor));
                        b.AddOp3(Opcode.OpenRead, srcCursor, srcRoot, 0);
                        int endLbl = b.MakeLabel();
                        srcLoopEndLabels.Add((srcCursor, endLbl));
                    }
                }

                var ctasResultExprs = ExpandResultColumns(ct.AsSelect.Columns, ctasCtx);
                int nCtasCols = ctasResultExprs.Count;
                int ctasBase = ctasCtx.AllocTemp(nCtasCols);
                int ctasRowid = ctasCtx.AllocTemp();
                int ctasRec = ctasCtx.AllocTemp();

                var ctasLoopTops = new List<int>();
                foreach (var (srcCursor, endLabel) in srcLoopEndLabels)
                {
                    b.AddOp2(Opcode.Rewind, srcCursor, endLabel);
                    ctasLoopTops.Add(b.Vdbe.NOp);
                }

                int ctasSkipRowLabel = 0;
                if (ct.AsSelect.Where != null)
                {
                    int condReg = ctasCtx.AllocTemp();
                    ExprCompiler.Compile(ct.AsSelect.Where, condReg, ctasCtx);
                    ctasSkipRowLabel = b.MakeLabel();
                    b.AddOp3(Opcode.IfNot, condReg, ctasSkipRowLabel, 1);
                }

                for (int i = 0; i < nCtasCols; i++)
                    ExprCompiler.Compile(ctasResultExprs[i].Expression!, ctasBase + i, ctasCtx);

                b.AddOp3(Opcode.NewRowid, tgtCursor, ctasRowid, 0);
                b.AddOp3(Opcode.MakeRecord, ctasBase, nCtasCols, ctasRec);
                b.AddOp3(Opcode.Insert, tgtCursor, ctasRec, ctasRowid);

                if (ct.AsSelect.Where != null)
                    b.ResolveLabel(ctasSkipRowLabel);

                for (int i = ctasLoopTops.Count - 1; i >= 0; i--)
                {
                    var (srcCursor2, endLabel2) = srcLoopEndLabels[i];
                    b.AddOp2(Opcode.Next, srcCursor2, ctasLoopTops[i]);
                    b.ResolveLabel(endLabel2);
                }
                b.AddOp1(Opcode.Close, tgtCursor);
            }
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropTable(DropTableStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        bool tableExists = schema.FindTable(dt.Table, dt.Schema ?? "main") != null;
        if (!dt.IfExists || tableExists)
            schema.RemoveTable(dt.Table, dt.Schema ?? "main");

        if (tableExists || !dt.IfExists)
        {
            var expectedType = dt.IsView ? "view" : "table";
            int nameReg = b.AllocReg(3);
            b.AllocCursor(1);
            b.AddOp4Str(Opcode.OpenWrite, 0, 1, 0, "satsavi_master");
            int endLbl  = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, 0, endLbl);
            int loopTop = b.Vdbe.NOp;
            b.AddOp4Str(Opcode.String8, 0, nameReg, 0, dt.Table);
            b.AddOp3(Opcode.Column, 0, 1, nameReg + 1);
            int neAddr = b.AddOp3(Opcode.Ne, nameReg, 0, nameReg + 1);
            b.AddOp4Str(Opcode.String8, 0, nameReg + 2, 0, expectedType);
            b.AddOp3(Opcode.Column, 0, 0, nameReg + 1);
            int neType = b.AddOp3(Opcode.Ne, nameReg + 2, 0, nameReg + 1);
            b.AddOp1(Opcode.Delete, 0);
            b.AddOp2(Opcode.Goto, 0, endLbl);
            b.JumpHere(neType);
            b.JumpHere(neAddr);
            b.AddOp2(Opcode.Next, 0, loopTop);
            b.ResolveLabel(endLbl);
            b.AddOp1(Opcode.Close, 0);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileCreateIndex(CreateIndexStmt ci, VdbeBuilder b, DatabaseSchema schema)
    {

        if (ci.IfNotExists && schema.FindIndex(ci.Index) != null)
        {
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        var table = schema.FindTable(ci.Table, ci.Schema ?? "main");
        if (table == null)
            throw new SatsaviDB.SatsaviException($"No such table: {ci.Table}");

        var idx = new IndexInfo
        {
            Name = ci.Index,
            TableName = ci.Table,
            TableRootPage = table.RootPage,
            Unique = ci.Unique,
        };

        foreach (var ic in ci.Columns)
        {
            bool isExpr = ic.Expr != null && ic.Expr.Kind != ExprKind.Column;
            string colName = isExpr ? "" : (ic.Expr?.Name ?? "");
            idx.Columns.Add(colName);
            int colIdx = isExpr ? -1 : table.ColumnIndex(colName);
            idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
            idx.Descending.Add(ic.Desc);
            idx.ColumnExprs.Add(isExpr ? ic.Expr : null);
        }

        idx.WhereExpr = ci.Where;
        schema.AddIndex(idx);

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        int tblCsr = 0;
        int idxCsr = 1;
        b.AllocCursor(2);
        b.AddOp3(Opcode.OpenRead, tblCsr, table.RootPage > 0 ? table.RootPage : 1, 0);
        b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, ci.Index);

        var ctx2 = new CompileContext { Builder = b, Schema = schema };
        ctx2.Tables.Add((ci.Table, table, tblCsr));

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tblCsr, endLabel);
        int loopTop = b.Vdbe.NOp;

        int nCols = idx.Columns.Count;

        int colsBase = ctx2.AllocTemp(nCols + 1);
        int rowidReg = colsBase + nCols;

        for (int ci2 = 0; ci2 < nCols; ci2++)
        {
            var icol = ci.Columns[ci2];
            if (icol.Expr != null && icol.Expr.Kind != ExprKind.Column)
                ExprCompiler.Compile(icol.Expr, colsBase + ci2, ctx2);
            else
                b.AddOp3(Opcode.Column, tblCsr, idx.ColumnIndexes[ci2], colsBase + ci2);
        }
        b.AddOp2(Opcode.Rowid, tblCsr, rowidReg);

        int skipIdxInsert = -1;
        if (idx.WhereExpr != null)
        {
            int condReg = ctx2.AllocTemp();
            ExprCompiler.Compile(idx.WhereExpr, condReg, ctx2);
            skipIdxInsert = b.AddOp3(Opcode.IfNot, condReg, 0, 1);
        }

        b.AddOp3(Opcode.IdxInsert, idxCsr, colsBase, nCols);

        if (skipIdxInsert >= 0)
            b.JumpHere(skipIdxInsert);

        b.AddOp2(Opcode.Next, tblCsr, loopTop);
        b.ResolveLabel(endLabel);


        {
            string idxSql = ci.OriginalSql ?? ReconstructCreateIndexSql(ci);
            int mBaseReg  = b.AllocReg(5);
            int mRecReg   = b.AllocReg(1);
            int mRowidReg = b.AllocReg(1);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg,     0, "index");
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 1, 0, ci.Index);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 2, 0, ci.Table);
            b.AddOp2(Opcode.Integer,    0, mBaseReg + 3);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 4, 0, idxSql);
            b.AddOp4Str(Opcode.OpenWrite, 2, 1, 0, "satsavi_master");
            b.AddOp3(Opcode.NewRowid,   2, mRowidReg, 0);
            b.AddOp3(Opcode.MakeRecord, mBaseReg, 5, mRecReg);
            b.AddOp3(Opcode.Insert,     2, mRecReg, mRowidReg);
            b.AddOp1(Opcode.Close,      2);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropIndex(DropIndexStmt di, VdbeBuilder b, DatabaseSchema schema)
    {

        schema.DropIndex(di.Index);

        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileAlterTable(AlterTableStmt alt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        var table = schema.FindTable(alt.Table, alt.Schema ?? "main");
        if (table == null) throw new SatsaviDB.SatsaviException($"No such table: {alt.Table}");
        switch (alt.Action)
        {
            case AlterAction.Rename:
            {
                string oldName = table.Name;
                string newName = alt.NewTableName!;
                schema.RemoveTable(oldName, table.Schema);
                table.Name = newName;
                schema.AddTable(table);

                foreach (var v in schema.AllTables().Where(t => t.IsView && t.ViewSql != null).ToList())
                {
                    v.ViewSql = ReplaceTableNameInSql(v.ViewSql!, oldName, newName);
                }
                break;
            }
            case AlterAction.RenameColumn:
                {
                    var col = table.FindColumn(alt.OldColumnName!);
                    if (col != null) col.Name = alt.NewColumnName!;
                    break;
                }
            case AlterAction.AddColumn:
                {
                    var cd = alt.NewColumn!;
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = cd.Name,
                        TypeName = cd.TypeName,
                        Index = table.Columns.Count,
                        NotNull = cd.NotNull,
                        DefaultExpr = cd.DefaultExpr,
                    });
                    break;
                }
            case AlterAction.DropColumn:
                {
                    string dropColName = alt.DropColumnName!;
                    int dropIdx = table.ColumnIndex(dropColName);
                    if (dropIdx < 0)
                        throw new SatsaviException($"no such column: \"{dropColName}\"");

                    if (table.Columns.Count == 1)
                        throw new SatsaviException($"cannot drop column \"{dropColName}\": it is the only column");

                    var dropCol = table.Columns[dropIdx];
                    if (dropCol.PrimaryKey || table.PkColumnIndex == dropIdx)
                        throw new SatsaviException($"cannot drop column \"{dropColName}\": it is part of the PRIMARY KEY");

                    var referencingIndexes = schema.IndexesForTable(alt.Table!)
                        .Where(ix => ix.Columns.Any(c =>
                            string.Equals(c, dropColName, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    if (referencingIndexes.Count > 0)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in index \"{referencingIndexes[0].Name}\"");

                    bool usedInFk = table.ForeignKeys.Any(fk =>
                        fk.LocalColIndex == dropIdx);
                    if (!usedInFk)
                        usedInFk = schema.AllTables().Any(t2 =>
                            t2.ForeignKeys.Any(fk2 =>
                                string.Equals(fk2.ParentTable, alt.Table, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(fk2.ParentColName, dropColName, StringComparison.OrdinalIgnoreCase)));
                    if (usedInFk)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a foreign key constraint");

                    bool usedInGenerated = table.Columns.Any(c =>
                        c.IsGenerated && c.GeneratedExpr != null &&
                        ExprReferencesColumn(c.GeneratedExpr, dropColName));
                    if (usedInGenerated)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a generated column expression");

                    bool usedInCheck = table.CheckExprs.Any(ce =>
                        ExprReferencesColumn(ce, dropColName));
                    if (usedInCheck)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a CHECK constraint");

                    int oldColCount = table.Columns.Count;
                    int rootPage = table.RootPage > 0 ? table.RootPage : 1;
                    int newColCount = oldColCount - 1;

                    int initAddr2 = b.AddOp1(Opcode.Init, 0);
                    b.JumpHere(initAddr2);
                    b.AddOp3(Opcode.Transaction, 0, 1, 0);

                    int rdCur = 0, wrCur = 1;
                    b.AllocCursor(2);
                    b.AddOp3(Opcode.OpenRead, rdCur, rootPage, 0);
                    b.AddOp3(Opcode.OpenWrite, wrCur, rootPage, 0);

                    int colBase = b.AllocReg(Math.Max(newColCount, 1));
                    int rowidReg = b.AllocReg(1);
                    int recReg = b.AllocReg(1);

                    int endLbl = b.MakeLabel();
                    b.AddOp2(Opcode.Rewind, rdCur, endLbl);
                    int loopTop = b.Vdbe.NOp;

                    int newIdx2 = 0;
                    for (int ci2 = 0; ci2 < oldColCount; ci2++)
                    {
                        if (ci2 == dropIdx) continue;
                        b.AddOp3(Opcode.Column, rdCur, ci2, colBase + newIdx2);
                        newIdx2++;
                    }
                    b.AddOp2(Opcode.Rowid, rdCur, rowidReg);
                    b.AddOp3(Opcode.MakeRecord, colBase, Math.Max(newColCount, 1), recReg);
                    b.AddOp3(Opcode.Insert, wrCur, recReg, rowidReg);

                    b.AddOp2(Opcode.Next, rdCur, loopTop);
                    b.ResolveLabel(endLbl);
                    b.AddOp1(Opcode.Close, rdCur);
                    b.AddOp1(Opcode.Close, wrCur);

                    table.Columns.RemoveAt(dropIdx);
                    for (int i = 0; i < table.Columns.Count; i++) table.Columns[i].Index = i;
                    if (table.PkColumnIndex > dropIdx) table.PkColumnIndex--;

                    foreach (var ix in schema.IndexesForTable(alt.Table!).ToList())
                    {
                        for (int ki = 0; ki < ix.ColumnIndexes.Count; ki++)
                            if (ix.ColumnIndexes[ki] > dropIdx) ix.ColumnIndexes[ki]--;
                    }

                    b.AddOp0(Opcode.Halt);
                    break;
                }
            case AlterAction.DropConstraint:
                {
                    if (alt.ConstraintName != null)
                        table.CheckExprs.RemoveAll(e => string.Equals(e.Alias, alt.ConstraintName, StringComparison.OrdinalIgnoreCase));
                    break;
                }
            case AlterAction.AlterColumnDropNotNull:
                {
                    var col = table.FindColumn(alt.AlterColumnName!);
                    if (col == null) throw new SatsaviException($"no such column: {alt.AlterColumnName}");
                    col.NotNull = false;
                    break;
                }
            case AlterAction.AlterColumnSetNotNull:
                {
                    var col = table.FindColumn(alt.AlterColumnName!);
                    if (col == null) throw new SatsaviException($"no such column: {alt.AlterColumnName}");
                    col.NotNull = true;
                    break;
                }
            case AlterAction.AddConstraintCheck:
                {
                    var expr = alt.AddCheckExpr!;
                    expr.Alias = alt.ConstraintName;
                    table.CheckExprs.Add(expr);
                    break;
                }
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileAnalyze(AnalyzeStmt ana, VdbeBuilder b, DatabaseSchema schema)
    {

        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        b.AddOp4Str(Opcode.Analyze, 0, 0, 0, ana.Schema ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileCreateVirtualTable(CreateVirtualTableStmt cvt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp4Str(Opcode.CreateVirtualTable, 0, 0, 0,
            $"{cvt.Name}|||{cvt.ModuleName}|||{string.Join("|||", cvt.ModuleArgs)}");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileReindex(ReindexStmt rei, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var targets = new List<(TableInfo table, IndexInfo idx)>();
        if (rei.Target != null)
        {

            var tbl = schema.FindTable(rei.Target, rei.Schema ?? "main");
            if (tbl != null)
            {
                foreach (var idx in schema.IndexesForTable(tbl.Name))
                    targets.Add((tbl, idx));
            }
            else
            {
                var ix = schema.FindIndex(rei.Target);
                if (ix != null)
                {
                    var t2 = schema.FindTable(ix.TableName, rei.Schema ?? "main");
                    if (t2 != null) targets.Add((t2, ix));
                }
            }
        }
        else
        {

            foreach (var tbl in schema.Tables)
                foreach (var idx in schema.IndexesForTable(tbl.Name))
                    targets.Add((tbl, idx));
        }

        foreach (var (table, idx) in targets)
        {
            int tblCsr2 = 0, idxCsr2 = 1;
            b.AllocCursor(2);
            b.AddOp3(Opcode.OpenRead, tblCsr2, table.RootPage > 0 ? table.RootPage : 1, 0);
            b.AddOp4Str(Opcode.OpenIndex, idxCsr2, 0, 0, idx.Name);

            b.AddOp2(Opcode.EphClear, idxCsr2, 0);

            var rctx = new CompileContext { Builder = b, Schema = schema };
            rctx.Tables.Add((table.Name, table, tblCsr2));

            int endLbl2 = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, tblCsr2, endLbl2);
            int loopTop2 = b.Vdbe.NOp;

            int nIdxCols = idx.Columns.Count;
            int keysBase = rctx.AllocTemp(nIdxCols + 1);
            int idxRreg = keysBase + nIdxCols;

            for (int ci3 = 0; ci3 < nIdxCols; ci3++)
            {
                int colPos = idx.ColumnIndexes.Count > ci3 ? idx.ColumnIndexes[ci3] : ci3;
                b.AddOp3(Opcode.Column, tblCsr2, colPos, keysBase + ci3);
            }
            b.AddOp2(Opcode.Rowid, tblCsr2, idxRreg);

            int keyRec2 = rctx.AllocTemp();
            b.AddOp3(Opcode.MakeRecord, keysBase, nIdxCols + 1, keyRec2);
            b.AddOp4Str(Opcode.IdxInsert, idxCsr2, keyRec2, 0, idx.Name);

            b.AddOp2(Opcode.Next, tblCsr2, loopTop2);
            b.ResolveLabel(endLbl2);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileCreateTrigger(CreateTriggerStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {

        if (!ct.IfNotExists || !schema.TriggerExists(ct.Name, ct.Schema ?? "main"))
        {
            var trig = new TriggerInfo
            {
                Name = ct.Name,
                Schema = ct.Schema ?? "main",
                Timing = ct.Timing,
                Event = ct.Event,
                Table = ct.Table,
                When = ct.When,
                Body = ct.Body,
                UpdateCols = ct.UpdateCols,
            };
            schema.AddTrigger(trig);
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropTrigger(DropTriggerStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        if (!dt.IfExists || schema.TriggerExists(dt.Name, dt.Schema ?? "main"))
            schema.DropTrigger(dt.Name, dt.Schema ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileBegin(BeginStmt beg, VdbeBuilder b)
    {
        int mode = beg.Mode switch
        {
            TransactionMode.Immediate => 1,
            TransactionMode.Exclusive => 2,
            _ => 0,
        };
        b.AddOp3(Opcode.Transaction, 0, mode, 0);

        b.AddOp1(Opcode.AutoCommit, 0);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileCommit(VdbeBuilder b)
    {

        b.AddOp1(Opcode.AutoCommit, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileRollback(RollbackStmt rb, VdbeBuilder b)
    {
        if (rb.Savepoint != null)
        {

            b.AddOp4Str(Opcode.Savepoint, 2, 0, 0, rb.Savepoint);
        }
        else
        {

            b.AddOp2(Opcode.AutoCommit, 1, 1);
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileSavepoint(SavepointStmt sp, VdbeBuilder b)
    {
        b.AddOp4Str(Opcode.Savepoint, 0, 0, 0, sp.Name);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileRelease(ReleaseStmt rel, VdbeBuilder b)
    {
        b.AddOp4Str(Opcode.Savepoint, 1, 0, 0, rel.Name);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompilePragma(PragmaStmt pr, VdbeBuilder b, DatabaseSchema schema)
    {
        string name = pr.Name.ToLowerInvariant();

        switch (name)
        {

            case "table_info":
            case "table_xinfo":
                {
                    string tblName = pr.Value is Expr vExpr ? ExprLiteralString(vExpr) ?? "" : "";
                    var tbl = schema.FindTable(tblName, pr.Schema ?? "main");
                    if (tbl == null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }

                    b.SetNumCols(6);
                    b.SetColName(0, 0, "cid");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "notnull");
                    b.SetColName(4, 0, "dflt_value");
                    b.SetColName(5, 0, "pk");

                    for (int ci = 0; ci < tbl.Columns.Count; ci++)
                    {
                        var col = tbl.Columns[ci];
                        int r = b.AllocReg(6);
                        b.AddOp2(Opcode.Integer, ci, r);
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, col.Name);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, col.TypeName ?? "");
                        b.AddOp2(Opcode.Integer, col.NotNull ? 1 : 0, r + 3);
                        b.AddOp2(Opcode.Null, 0, r + 4);
                        b.AddOp2(Opcode.Integer, col.PrimaryKey ? 1 : 0, r + 5);
                        b.AddOp2(Opcode.ResultRow, r, 6);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_key_list":
                {
                    string tblName = pr.Value is Expr vExpr2 ? ExprLiteralString(vExpr2) ?? "" : "";
                    var tbl = schema.FindTable(tblName, pr.Schema ?? "main");
                    if (tbl == null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }

                    b.SetNumCols(8);
                    b.SetColName(0, 0, "id");
                    b.SetColName(1, 0, "seq");
                    b.SetColName(2, 0, "table");
                    b.SetColName(3, 0, "from");
                    b.SetColName(4, 0, "to");
                    b.SetColName(5, 0, "on_update");
                    b.SetColName(6, 0, "on_delete");
                    b.SetColName(7, 0, "match");

                    for (int fi = 0; fi < tbl.ForeignKeys.Count; fi++)
                    {
                        var fk = tbl.ForeignKeys[fi];
                        string fromCol = fi < tbl.Columns.Count ? tbl.Columns[fk.LocalColIndex].Name : "";
                        int r = b.AllocReg(8);
                        b.AddOp2(Opcode.Integer, fi, r);
                        b.AddOp2(Opcode.Integer, 0, r + 1);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, fk.ParentTable);
                        b.AddOp4Str(Opcode.String8, 0, r + 3, 0, fromCol);
                        b.AddOp4Str(Opcode.String8, 0, r + 4, 0, fk.ParentColName ?? "");
                        b.AddOp4Str(Opcode.String8, 0, r + 5, 0, fk.OnUpdate.ToString().ToUpperInvariant());
                        b.AddOp4Str(Opcode.String8, 0, r + 6, 0, fk.OnDelete.ToString().ToUpperInvariant());
                        b.AddOp4Str(Opcode.String8, 0, r + 7, 0, "NONE");
                        b.AddOp2(Opcode.ResultRow, r, 8);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "index_list":
                {
                    string tblName2 = pr.Value is Expr vExpr3 ? ExprLiteralString(vExpr3) ?? "" : "";
                    b.SetNumCols(5);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "unique");
                    b.SetColName(3, 0, "origin");
                    b.SetColName(4, 0, "partial");
                    int seq = 0;
                    foreach (var idx in schema.IndexesForTable(tblName2))
                    {
                        int r = b.AllocReg(5);
                        b.AddOp2(Opcode.Integer, seq++, r);
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, idx.Name);
                        b.AddOp2(Opcode.Integer, idx.Unique ? 1 : 0, r + 2);
                        b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "c");
                        b.AddOp2(Opcode.Integer, 0, r + 4);
                        b.AddOp2(Opcode.ResultRow, r, 5);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "database_list":
                {
                    b.SetNumCols(3);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "file");
                    int r = b.AllocReg(3);
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp4Str(Opcode.String8, 0, r + 1, 0, "main");
                    b.AddOp4Str(Opcode.String8, 0, r + 2, 0, "");
                    b.AddOp2(Opcode.ResultRow, r, 3);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "schema_version":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "schema_version");
                    if (pr.Value != null)
                    {
                        int newVal = pr.Value is Expr sv ? (int)(ExprLiteralInt(sv) ?? 0) : 0;
                        int r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newVal, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 1);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        int r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 1);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "user_version":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "user_version");
                    if (pr.Value != null)
                    {
                        int newVal = pr.Value is Expr uv ? (int)(ExprLiteralInt(uv) ?? 0) : 0;
                        int r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newVal, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 6);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        int r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 6);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "integrity_check":
            case "quick_check":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "integrity_check");
                    int r = b.AllocReg();
                    b.AddOp4Str(Opcode.String8, 0, r, 0, "ok");
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_keys":
                {
                    if (pr.Value != null)
                    {

                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1);
                        b.SetColName(0, 0, "foreign_keys");
                        int r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, 1, r);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "journal_mode":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp4Str(Opcode.String8, 0, r, 0, "memory");
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "journal_mode");
                    return;
                }

            case "synchronous":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 2, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "synchronous");
                    return;
                }

            case "cache_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, -2000, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "cache_size");
                    return;
                }

            case "page_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.ReadDbPageSize, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "page_size");
                    return;
                }

            case "application_id":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "application_id");
                    if (pr.Value != null)
                    {
                        var newAppId = pr.Value is Expr av ? (int)(ExprLiteralInt(av) ?? 0) : 0;
                        var r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newAppId, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 8);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        var r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 8);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }


            case "index_info":
            case "index_xinfo":
                {
                    string idxName = pr.Value is Expr vIdx ? ExprLiteralString(vIdx) ?? "" : "";
                    var idx2 = schema.FindIndex(idxName);
                    b.SetNumCols(3);
                    b.SetColName(0, 0, "seqno");
                    b.SetColName(1, 0, "cid");
                    b.SetColName(2, 0, "name");
                    if (idx2 != null)
                    {
                        var tblI = schema.FindTable(idx2.TableName, pr.Schema ?? "main");
                        for (int ci = 0; ci < idx2.Columns.Count; ci++)
                        {
                            string colN = idx2.Columns[ci];
                            int colId = idx2.ColumnIndexes.Count > ci ? idx2.ColumnIndexes[ci] : -1;
                            int r = b.AllocReg(3);
                            b.AddOp2(Opcode.Integer, ci, r);
                            b.AddOp2(Opcode.Integer, colId, r + 1);
                            b.AddOp4Str(Opcode.String8, 0, r + 2, 0, colN);
                            b.AddOp2(Opcode.ResultRow, r, 3);
                        }
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "page_count":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "page_count");
                    var r = b.AllocReg();
                    b.AddOp2(Opcode.Pagecount, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "freelist_count":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "freelist_count");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "max_page_count":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "max_page_count");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 1073741823, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "busy_timeout":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "timeout");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "wal_autocheckpoint":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "wal_autocheckpoint");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 1000, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "wal_checkpoint":
                {
                    b.SetNumCols(3);
                    b.SetColName(0, 0, "busy");
                    b.SetColName(1, 0, "log");
                    b.SetColName(2, 0, "checkpointed");
                    int r = b.AllocReg(3);
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.Integer, 0, r + 1);
                    b.AddOp2(Opcode.Integer, 0, r + 2);
                    b.AddOp2(Opcode.ResultRow, r, 3);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "optimize":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "message");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "mmap_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "mmap_size");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "secure_delete":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "secure_delete");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "soft_heap_limit":
            case "hard_heap_limit":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "threads":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "threads");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "data_version":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "data_version");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 1, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }


            case "ignore_check_constraints":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "ignore_check_constraints");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "shrink_memory":
                {
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(0);
                    return;
                }

            case "compile_options":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "compile_options");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "stats":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "tbl");
                    b.SetColName(1, 0, "idx");
                    b.SetColName(2, 0, "wdth");
                    b.SetColName(3, 0, "hght");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "cell_size_check":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "cell_size_check");
                    return;
                }

            case "lock_status":
                {
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(2);
                    b.SetColName(0, 0, "database");
                    b.SetColName(0, 1, "status");
                    return;
                }

            case "table_list":
                {
                    b.SetNumCols(6);
                    b.SetColName(0, 0, "schema");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "ncol");
                    b.SetColName(4, 0, "wr");
                    b.SetColName(5, 0, "strict");
                    foreach (var tbl in schema.Tables)
                    {
                        int r = b.AllocReg(6);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, tbl.Schema ?? "main");
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, tbl.Name);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, "table");
                        b.AddOp2(Opcode.Integer, tbl.Columns.Count, r + 3);
                        b.AddOp2(Opcode.Integer, tbl.WithoutRowid ? 1 : 0, r + 4);
                        b.AddOp2(Opcode.Integer, 0, r + 5);
                        b.AddOp2(Opcode.ResultRow, r, 6);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "function_list":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "name");
                    b.SetColName(1, 0, "builtin");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "enc");
                    foreach (var fnName in SatsaviDB.Functions.FunctionRegistry.GetAllNames())
                    {
                        int r = b.AllocReg(4);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, fnName);
                        b.AddOp2(Opcode.Integer, 1, r + 1);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, "s");
                        b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "utf8");
                        b.AddOp2(Opcode.ResultRow, r, 4);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "pragma_list":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "name");
                    string[] pragmaNames = {
                    "analysis_limit", "application_id", "auto_vacuum", "automatic_index",
                    "busy_timeout", "cache_size", "cache_spill", "case_sensitive_like",
                    "cell_size_check",
                    "checkpoint_fullfsync", "collation_list", "compile_options", "count_changes",
                    "data_store_directory", "data_version", "database_list", "default_cache_size",
                    "defer_foreign_keys", "empty_result_callbacks", "encoding", "foreign_key_check",
                    "foreign_key_list", "foreign_keys", "freelist_count", "full_column_names",
                    "fullfsync", "function_list", "hard_heap_limit", "ignore_check_constraints",
                    "incremental_vacuum", "index_info", "index_list", "index_xinfo",
                    "integrity_check", "journal_mode", "journal_size_limit", "legacy_alter_table",
                    "legacy_file_format", "locking_mode", "lock_status", "log",
                    "max_page_count", "mmap_size", "module_list", "optimize",
                    "page_count", "page_size", "parser_trace", "pragma_list",
                    "query_only", "quick_check", "read_uncommitted", "recursive_triggers",
                    "reverse_unordered_selects", "schema_version", "secure_delete",
                    "short_column_names", "shrink_memory", "soft_heap_limit", "stats",
                    "synchronous", "table_info", "table_list", "table_xinfo",
                    "temp_store", "temp_store_directory", "threads", "trusted_schema",
                    "user_version", "vdbe_addoptrace", "vdbe_debug", "vdbe_listing",
                    "vdbe_trace", "wal_autocheckpoint", "wal_checkpoint", "wal_hook",
                    "writable_schema"
                };
                    foreach (var pn in pragmaNames)
                    {
                        int r = b.AllocReg(1);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, pn);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "analysis_limit":
            case "automatic_index":
            case "cache_spill":
            case "checkpoint_fullfsync":
            case "count_changes":
            case "default_cache_size":
            case "empty_result_callbacks":
            case "fullfsync":
            case "journal_size_limit":
            case "legacy_alter_table":
            case "legacy_file_format":
            case "reverse_unordered_selects":
            case "short_column_names":
            case "temp_store_directory":
            case "trusted_schema":
            case "vdbe_addoptrace":
            case "vdbe_debug":
            case "wal_hook":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "parser_trace":
            case "query_only":
            case "vdbe_listing":
            case "vdbe_trace":
            case "case_sensitive_like":
            case "writable_schema":
            case "recursive_triggers":
            case "read_uncommitted":
            case "defer_foreign_keys":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int vv = 0;
                        if (pr.Value is Expr valE)
                        {
                            if (valE.Kind == ExprKind.Lit_Int) vv = (int)valE.IntVal;
                            else if (valE.Kind == ExprKind.Lit_String && valE.StrVal != null)
                                vv = valE.StrVal == "0" ? 0 : 1;
                        }
                        b.AddOp2(Opcode.Integer, vv, r);
                        b.AddOp4Str(Opcode.SetDbFlag, vv, r, 0, pr.Name);
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                        b.AddOp4Str(Opcode.GetDbFlag, 0, r, 0, pr.Name);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "auto_vacuum":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int vv = 0;
                        if (pr.Value is Expr avE)
                        {
                            if (avE.Kind == ExprKind.Lit_Int) vv = (int)avE.IntVal;
                            else if (avE.Kind == ExprKind.Lit_String && avE.StrVal != null)
                                vv = avE.StrVal.ToLowerInvariant() switch { "none" => 0, "full" => 1, "incremental" => 2, _ => int.TryParse(avE.StrVal, out var pi) ? pi : 0 };
                        }
                        b.AddOp2(Opcode.Integer, vv, r);
                        b.AddOp4Str(Opcode.SetDbInt, vv, r, 0, "auto_vacuum");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "auto_vacuum");
                        b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "auto_vacuum");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "locking_mode":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        string lmVal = "normal";
                        if (pr.Value is Expr lmE && lmE.Kind == ExprKind.Lit_String && lmE.StrVal != null)
                            lmVal = lmE.StrVal.ToLowerInvariant() is "exclusive" ? "exclusive" : "normal";
                        b.AddOp4Str(Opcode.SetDbStr, 0, r, 0, $"locking_mode|||{lmVal}");
                        b.AddOp4Str(Opcode.String8, 0, r, 0, lmVal);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.SetNumCols(1); b.SetColName(0, 0, "locking_mode");
                        b.AddOp0(Opcode.Halt);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "locking_mode");
                        b.AddOp4Str(Opcode.GetDbStr, 0, r, 0, "locking_mode");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "encoding":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        string encVal = "UTF-8";
                        if (pr.Value is Expr encE && encE.Kind == ExprKind.Lit_String && encE.StrVal != null)
                            encVal = encE.StrVal.ToUpperInvariant() is "UTF-16" or "UTF-16LE" or "UTF-16BE" ? encE.StrVal.ToUpper() : "UTF-8";
                        b.AddOp4Str(Opcode.SetDbStr, 0, r, 0, $"encoding|||{encVal}");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "encoding");
                        b.AddOp4Str(Opcode.GetDbStr, 0, r, 0, "encoding");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "temp_store":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            case "data_store_directory":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            case "collation_list":
                {
                    b.SetNumCols(2);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    string[] colls = { "BINARY", "NOCASE", "RTRIM" };
                    for (int ci = 0; ci < colls.Length; ci++)
                    {
                        int cr = b.AllocReg(2);
                        b.AddOp2(Opcode.Integer, ci, cr);
                        b.AddOp4Str(Opcode.String8, 0, cr + 1, 0, colls[ci]);
                        b.AddOp2(Opcode.ResultRow, cr, 2);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "module_list":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "name");
                    foreach (var mn in new[] { "json_each", "json_tree", "jsonb_each", "jsonb_tree" })
                    {
                        int mr = b.AllocReg(1);
                        b.AddOp4Str(Opcode.String8, 0, mr, 0, mn);
                        b.AddOp2(Opcode.ResultRow, mr, 1);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_key_check":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "table");
                    b.SetColName(1, 0, "rowid");
                    b.SetColName(2, 0, "parent");
                    b.SetColName(3, 0, "fkid");
                    string? fkTblTarget = pr.Value is Expr fkExpr ? ExprLiteralString(fkExpr) : null;
                    var baseReg = b.AllocReg(4);
                    b.AddOp4Str(Opcode.ForeignKeyCheck, baseReg, 0, 0, fkTblTarget ?? "");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "incremental_vacuum":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            default:
                {
                    if (pr.Value == null)
                    {
                        int reg = b.AllocReg();
                        b.AddOp4Str(Opcode.String8, 0, reg, 0, pr.Name);
                        b.AddOp2(Opcode.ResultRow, reg, 1);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(1);
                        b.SetColName(0, 0, pr.Name);
                    }
                    else
                    {
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    return;
                }
        }
    }

    private static string? ExprLiteralString(Expr e)
    {
        if (e.Kind == ExprKind.Lit_String) return e.StrVal;
        if (e.Kind == ExprKind.Column) return e.Name;
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal.ToString();
        return null;
    }

    private static long? ExprLiteralInt(Expr e)
    {
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal;
        if (e.Kind == ExprKind.Lit_String && long.TryParse(e.StrVal, out var v)) return v;
        if (e.Kind == ExprKind.Column && long.TryParse(e.Name, out var v2)) return v2;
        return null;
    }

    private static List<ResultColumn> ExpandResultColumns(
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

    private static void EmitTriggers(string table, TriggerEvent evt, TriggerTiming timing,
        DatabaseSchema schema, VdbeBuilder b,
        int newRowBase = 0, int nCols = 0, int oldRowBase = 0,
        IEnumerable<string>? updatedCols = null)
    {
        foreach (var trig in schema.TriggersForTable(table, evt, timing, updatedCols))
        {
            string whenSql = trig.When != null ? StatementSerializer.ExprToSql(trig.When) : "";
            foreach (var bodyStmt in trig.Body)
            {
                string sql;
                try { sql = StatementSerializer.ToSql(bodyStmt); }
                catch { continue; }

                string encoded = table + "\x01" + whenSql + "\x02" + sql;
                b.AddOp4Str(Opcode.VCallStmt, newRowBase, nCols, oldRowBase, encoded);
            }
        }
    }

    private static TableInfo MakeStubTable(string name)
        => new TableInfo { Name = name, Schema = "main" };

    private static TableInfo MakeSubSelectTableInfo(string alias, Select subSel, List<string>? columnNames = null)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };

        var branch = subSel;
        while (branch.Prior != null) branch = branch.Prior;
        int idx = 0;
        foreach (var col in branch.Columns)
        {
            string colName = (columnNames != null && idx < columnNames.Count)
                ? columnNames[idx]
                : col.Alias ?? (col.Expression?.Kind == ExprKind.Column ? col.Expression.Name ?? $"col{idx}" : $"col{idx}");
            ti.Columns.Add(new ColumnInfo { Name = colName, Index = idx++ });
        }
        return ti;
    }
    
    private static void SetupDmlCtes(List<CteDefinition> ctes, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
    {
        var processedCtes = new List<CteDefinition>();
        var prefixParts = new System.Collections.Generic.List<string>();
        for (int ci = 0; ci < ctes.Count; ci++)
        {
            var cte = ctes[ci];
            int cteCur = cteCursorBase + ci;
            b.AllocCursor(cteCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCur, 0);
            var cteTi = MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);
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

    private static TableInfo MakeTvfTableInfo(string funcName, string alias)
    {
        string fn = funcName.ToLowerInvariant();
        if (fn == "pragma_table_info" || fn == "pragma_table_xinfo")
        {
            var ti2 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols2 = { "cid", "name", "type", "notnull", "dflt_value", "pk" };
            for (int i = 0; i < cols2.Length; i++)
                ti2.Columns.Add(new ColumnInfo { Name = cols2[i], Index = i });
            return ti2;
        }
        if (fn == "generate_series")
        {
            var ti3 = new TableInfo { Name = alias, Schema = "main" };
            ti3.Columns.Add(new ColumnInfo { Name = "value", Index = 0 });
            return ti3;
        }
        if (fn == "pragma_index_list")
        {
            var ti4 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols4 = { "seq", "name", "unique", "origin", "partial" };
            for (int i = 0; i < cols4.Length; i++)
                ti4.Columns.Add(new ColumnInfo { Name = cols4[i], Index = i });
            return ti4;
        }
        return MakeJsonEachTableInfo(alias);
    }

    private static TableInfo MakeJsonEachTableInfo(string alias)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };
        string[] cols = { "key", "value", "type", "atom", "id", "parent", "fullkey", "path" };
        for (int i = 0; i < cols.Length; i++)
            ti.Columns.Add(new ColumnInfo { Name = cols[i], Index = i });
        return ti;
    }

    private static void EmitReturningFromRegs(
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
        int scanPosReg  = ctx.AllocTemp();
        int nextPosReg  = ctx.AllocTemp();
        int tempKeyReg  = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanPosReg);
        int scanTop  = b.Vdbe.NOp;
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
        int scanTop  = b.Vdbe.NOp;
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
        // wCumeDistNumReg = scanPos - wPartStartReg + 1  (1-based partition-relative position of last peer)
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

    private static bool ExprReferencesColumn(Expr? e, string colName)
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

    private static void EmitStrictTypeChecks(TableInfo table, int baseReg, VdbeBuilder b)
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

    private static void EmitCheckConstraints(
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

    private static void EmitForeignKeyInsertCheck(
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

    private static void EmitForeignKeyDeleteCheck(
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

    private static void EmitForeignKeyUpdateCheck(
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

    private sealed class WhereTerm
    {
        public string ColName = "";
        public string TableAlias = "";
        public string Op = "";
        public Expr ValueExpr = null!;
        public bool Reversed;
        public string? ExprSql;
    }

    private sealed class QueryPlan
    {
        public enum PlanType { FullScan, RowidEquality, IndexEquality, IndexRange }
        public PlanType Type = PlanType.FullScan;
        public WhereTerm? EqualityTerm;
        public WhereTerm? LowerBound;
        public WhereTerm? UpperBound;
        public string? LowerOp;
        public string? UpperOp;
        public string? IndexName;
        public List<WhereTerm> UsedTerms = new();
        public List<WhereTerm> RemainingTerms = new();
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
            int minOrMax = (colIdx - 1) % 2; // 0=min coord col, 1=max coord col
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
    private static string FlipOp(string op) => op switch
    {
        "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op
    };

    private static List<WhereTerm> CollectWhereTerms(Expr? where)
    {
        var result = new List<WhereTerm>();
        if (where == null) return result;
        CollectWhereTermsRec(where, result);
        return result;
    }

    private static void CollectWhereTermsRec(Expr e, List<WhereTerm> result)
    {
        if (e.Kind == ExprKind.Binary &&
            string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase))
        {
            if (e.Args?.Count > 0 && e.Args[0] != null) CollectWhereTermsRec(e.Args[0], result);
            if (e.Args?.Count > 1 && e.Args[1] != null) CollectWhereTermsRec(e.Args[1], result);
            return;
        }
        var term = TryExtractColTerm(e);
        if (term != null) result.Add(term);
    }

    private static WhereTerm? TryExtractColTerm(Expr e)
    {
        if (e.Kind != ExprKind.Binary) return null;
        string? op = e.Name switch
        {
            "=" => "=",
            "<" => "<",
            "<=" => "<=",
            ">" => ">",
            ">=" => ">=",
            _ => null,
        };
        if (op == null) return null;

        var lhs = e.Args?.Count > 0 ? e.Args[0] : null;
        var rhs = e.Args?.Count > 1 ? e.Args[1] : null;
        if (lhs == null || rhs == null) return null;

        if (lhs.Kind == ExprKind.Column && IsLiteralOrParam(rhs))
        {
            string name = lhs.Name ?? "";
            string alias = lhs.TableName ?? "";
            return new WhereTerm { ColName = name, TableAlias = alias, Op = op, ValueExpr = rhs };
        }

        if (rhs.Kind == ExprKind.Column && IsLiteralOrParam(lhs))
        {
            string name = rhs.Name ?? "";
            string alias = rhs.TableName ?? "";

            string flippedOp = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };
            return new WhereTerm { ColName = name, TableAlias = alias, Op = flippedOp, ValueExpr = lhs, Reversed = true };
        }

        if (lhs.Kind == ExprKind.Function && IsLiteralOrParam(rhs))
        {
            string exprSql = StatementSerializer.ExprToSql(lhs).ToLowerInvariant();
            return new WhereTerm { ColName = "", TableAlias = "", Op = op, ValueExpr = rhs, ExprSql = exprSql };
        }

        if (rhs.Kind == ExprKind.Function && IsLiteralOrParam(lhs))
        {
            string exprSql = StatementSerializer.ExprToSql(rhs).ToLowerInvariant();
            string flippedOp = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };
            return new WhereTerm { ColName = "", TableAlias = "", Op = flippedOp, ValueExpr = lhs, Reversed = true, ExprSql = exprSql };
        }

        return null;
    }

    private static bool IsLiteralOrParam(Expr e)
        => e.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String
                  or ExprKind.Lit_Blob or ExprKind.Lit_Null or ExprKind.Variable;

    private static bool IsIntegerPrimaryKey(ColumnInfo col)
        => col.PrimaryKey &&
           (col.TypeName ?? "").StartsWith("INT", StringComparison.OrdinalIgnoreCase);

    private static bool ExprRefsOnlyOuterCursors(Expr? e, int innerCursor, CompileContext ctx)
    {
        if (e == null) return true;
        switch (e.Kind)
        {
            case ExprKind.Column:
            {
                var (cur, _) = ctx.ResolveColumn(e.TableName, e.Name ?? "");
                if (cur >= innerCursor) return false;
                break;
            }
            case ExprKind.Rowid:
            {
                if (e.TableName == null) return false;
                var (cur, _) = ctx.ResolveColumn(e.TableName, "rowid");
                if (cur >= innerCursor) return false;
                break;
            }
            case ExprKind.Subquery:
            case ExprKind.In_Select:
            case ExprKind.Exists:
                return false;
        }
        if (e.Args != null)
            foreach (var a in e.Args)
                if (!ExprRefsOnlyOuterCursors(a, innerCursor, ctx)) return false;
        return true;
    }

    private static Expr? TryGetRowidJoinProbe(
        Expr? joinOn, int innerCursor, TableInfo? innerTable, CompileContext ctx)
    {
        if (joinOn == null) return null;
        if (innerTable == null || innerTable.WithoutRowid) return null;
        if (innerTable.RootPage <= 0) return null;
        if (joinOn.Kind != ExprKind.Binary || joinOn.Name != "="
            || joinOn.Args == null || joinOn.Args.Count != 2) return null;

        bool IsInnerIpk(Expr e)
        {
            if (e.Kind == ExprKind.Rowid)
            {
                if (e.TableName == null) return false;
                var (cur, _) = ctx.ResolveColumn(e.TableName, "rowid");
                return cur == innerCursor;
            }
            if (e.Kind == ExprKind.Column)
            {
                var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
                if (cur != innerCursor) return false;
                return ci != null && IsIntegerPrimaryKey(ci);
            }
            return false;
        }

        var L = joinOn.Args[0];
        var R = joinOn.Args[1];
        if (IsInnerIpk(L) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx)) return R;
        if (IsInnerIpk(R) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx)) return L;
        return null;
    }

    private sealed class IndexJoinProbe
    {
        public string IndexName = "";
        public Expr OuterKeyExpr = null!;
        public Expr? Residual;
    }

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

            foreach (var idx in schema.IndexesForTable(innerTable.Name))
            {
                if (idx.Columns.Count == 0) continue;
                if (idx.WhereExpr != null) continue;
                if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null) continue;
                if (!string.Equals(idx.Columns[0], innerColName, StringComparison.OrdinalIgnoreCase)) continue;

                Expr? residual = null;
                for (int rj = 0; rj < conjuncts.Count; rj++)
                {
                    if (rj == ci) continue;
                    var cc = conjuncts[rj];
                    residual = residual == null ? cc : new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = "AND",
                        Args = new List<Expr> { residual, cc }
                    };
                }
                return new IndexJoinProbe { IndexName = idx.Name, OuterKeyExpr = outerExpr!, Residual = residual };
            }
        }
        return null;
    }

    private static QueryPlan SelectQueryPlan(
        List<WhereTerm> terms, string alias, TableInfo ti, DatabaseSchema schema)
    {
        var plan = new QueryPlan();
        plan.RemainingTerms.AddRange(terms);

        var pkCol = ti.Columns.FirstOrDefault(c => IsIntegerPrimaryKey(c));
        if (pkCol != null)
        {
            var eqTerm = terms.FirstOrDefault(t =>
                string.Equals(t.ColName, pkCol.Name, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                && t.Op == "=");
            if (eqTerm != null)
            {
                plan.Type = QueryPlan.PlanType.RowidEquality;
                plan.EqualityTerm = eqTerm;
                plan.UsedTerms.Add(eqTerm);
                plan.RemainingTerms.Remove(eqTerm);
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

            var eqTerm = terms.FirstOrDefault(t =>
                (isExprIdx
                    ? t.ExprSql != null && string.Equals(t.ExprSql, firstExprSql, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(t.ColName, firstCol, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                && t.Op == "=");
            if (eqTerm != null)
            {
                plan.Type = QueryPlan.PlanType.IndexEquality;
                plan.IndexName = idx.Name;
                plan.EqualityTerm = eqTerm;
                plan.UsedTerms.Add(eqTerm);
                plan.RemainingTerms.Remove(eqTerm);
                return plan;
            }

            var lbTerm = terms.FirstOrDefault(t =>
                (isExprIdx
                    ? t.ExprSql != null && string.Equals(t.ExprSql, firstExprSql, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(t.ColName, firstCol, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                && (t.Op == ">=" || t.Op == ">"));
            var ubTerm = terms.FirstOrDefault(t =>
                (isExprIdx
                    ? t.ExprSql != null && string.Equals(t.ExprSql, firstExprSql, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(t.ColName, firstCol, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(t.TableAlias) || string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                && (t.Op == "<=" || t.Op == "<"));

            if (lbTerm != null || ubTerm != null)
            {
                plan.Type = QueryPlan.PlanType.IndexRange;
                plan.IndexName = idx.Name;
                plan.LowerBound = lbTerm;
                plan.UpperBound = ubTerm;
                plan.LowerOp = lbTerm?.Op;
                plan.UpperOp = ubTerm?.Op;
                if (lbTerm != null) { plan.UsedTerms.Add(lbTerm); plan.RemainingTerms.Remove(lbTerm); }
                if (ubTerm != null) { plan.UsedTerms.Add(ubTerm); plan.RemainingTerms.Remove(ubTerm); }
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
            var srcTi = srcTbl ?? MakeStubTable(fi.TableName);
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
            var rTi = rTbl ?? MakeStubTable(rfi.TableName);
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
    
    private static string ReconstructCreateTableSql(CreateTableStmt ct)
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

    private static string ReplaceTableNameInSql(string sql, string oldName, string newName)
    {
        var result = System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?<![A-Za-z0-9_$""'`\[])(" + System.Text.RegularExpressions.Regex.Escape(oldName) + @")(?![A-Za-z0-9_$""'`\]])",
            newName,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return result;
    }

    private static string ReconstructCreateIndexSql(CreateIndexStmt ci)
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
}
