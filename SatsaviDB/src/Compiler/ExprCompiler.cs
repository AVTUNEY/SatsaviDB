using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public partial class CompileContext
{
    public VdbeBuilder Builder = null!;
    public DatabaseSchema Schema = null!;
    public List<(string? Alias, TableInfo Table, int Cursor)> Tables = new();

    public (int cursor, int col) ResolveColumn(string? tbl, string colName)
    {
        foreach (var (alias, table, cursor) in Tables)
        {

            if (tbl != null)
            {
                bool matchAlias = alias != null && string.Equals(alias, tbl, StringComparison.OrdinalIgnoreCase);
                bool matchName = string.Equals(table.Name, tbl, StringComparison.OrdinalIgnoreCase);
                if (!matchAlias && !matchName) continue;
            }
            int col = table.ColumnIndex(colName);
            if (col >= 0) return (cursor, col);
        }

        return (0, 0);
    }

    public (int cursor, int col, ColumnInfo? colInfo) ResolveColumnFull(string? tbl, string colName)
    {
        foreach (var (alias, table, cursor) in Tables)
        {
            if (tbl != null)
            {
                bool matchAlias = alias != null && string.Equals(alias, tbl, StringComparison.OrdinalIgnoreCase);
                bool matchName = string.Equals(table.Name, tbl, StringComparison.OrdinalIgnoreCase);
                if (!matchAlias && !matchName) continue;
            }
            int col = table.ColumnIndex(colName);
            if (col >= 0) return (cursor, col, table.Columns[col]);
        }
        return (0, 0, null);
    }

    public int AllocTemp(int n = 1) => Builder.AllocReg(n);

    public Dictionary<string, (int cursor, TableInfo ti)> CteDefs = new(StringComparer.OrdinalIgnoreCase);
    public string CtePrefix = "";
    public int RowBaseReg = -1;
    public TableInfo? RowTable;
    public string? RowTableName;
    public int NextCursor = 0;
    public int WindowCounterReg = -1;
    public int WindowRankReg = -1;
    public int WindowDenseRankReg = -1;
    public int WindowPrevKeyBase = -1;
    public int WindowCurKeyBase = -1;
    public int WindowNOrderBy = 0;
    public int WindowSorterCur = -1;
    public Dictionary<Expr, int>? WindowLagLeadSorterCols;
    public Dictionary<Expr, int>? WindowFirstLastNthSorterCols;
    public int WindowTotalRowsReg = -1;
    public int WindowPartStartReg = -1;
    public int WindowCumeDistNumReg = -1;

    public Dictionary<Expr, int>? WindowAggRegs;

    public Dictionary<string, int>? HavingResultMap;

    public int AllocCursorNum() => NextCursor++;

    public CompileContext(CompileContext parent)
    {
        Builder = parent.Builder;
        Schema = parent.Schema;
        Tables = parent.Tables;
        CteDefs = parent.CteDefs;
        CtePrefix = parent.CtePrefix;
        RowBaseReg = parent.RowBaseReg;
        RowTable = parent.RowTable;
        RowTableName = parent.RowTableName;
        NextCursor = parent.NextCursor;
        WindowCounterReg = parent.WindowCounterReg;
        WindowRankReg = parent.WindowRankReg;
        WindowDenseRankReg = parent.WindowDenseRankReg;
        WindowPrevKeyBase = parent.WindowPrevKeyBase;
        WindowCurKeyBase = parent.WindowCurKeyBase;
        WindowNOrderBy = parent.WindowNOrderBy;
        WindowSorterCur = parent.WindowSorterCur;
        WindowLagLeadSorterCols = parent.WindowLagLeadSorterCols;
        WindowFirstLastNthSorterCols = parent.WindowFirstLastNthSorterCols;
        WindowTotalRowsReg = parent.WindowTotalRowsReg;
        WindowPartStartReg = parent.WindowPartStartReg;
        WindowCumeDistNumReg = parent.WindowCumeDistNumReg;
        WindowAggRegs = parent.WindowAggRegs;
    }
    public CompileContext() { }
}

public static class ExprCompiler
{

    private static bool IsCompileTimeConst(Expr e)
    {
        switch (e.Kind)
        {
            case ExprKind.Lit_Null:
            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
                return true;
            case ExprKind.Unary:
                return e.Args != null && e.Args.Count == 1 && IsCompileTimeConst(e.Args[0]);
            default:
                return false;
        }
    }

    public static int Compile(Expr expr, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;

        if (ctx.HavingResultMap != null
            && (expr.Kind == ExprKind.Function || expr.Kind == ExprKind.Column))
        {
            string key = StatementSerializer.ExprToSql(expr);
            if (ctx.HavingResultMap.TryGetValue(key, out int precompReg))
            {
                b.AddOp2(Opcode.SCopy, precompReg, targetReg);
                return targetReg;
            }
        }

        switch (expr.Kind)
        {

            case ExprKind.Lit_Null:
                b.AddOp2(Opcode.Null, 0, targetReg);
                break;

            case ExprKind.Lit_Int:
                if (expr.IntVal >= int.MinValue && expr.IntVal <= int.MaxValue)
                    b.AddOp2(Opcode.Integer, (int)expr.IntVal, targetReg);
                else
                    b.AddOp4(Opcode.Int64, 0, targetReg, 0,
                             new P4Union { I64 = expr.IntVal }, P4Type.Int64);
                break;

            case ExprKind.Lit_Float:
                b.AddOp4(Opcode.Real, 0, targetReg, 0,
                         new P4Union { R = expr.FloatVal }, P4Type.Real);
                break;

            case ExprKind.Lit_String:
                b.AddOp4Str(Opcode.String8, 0, targetReg, 0, expr.StrVal ?? "");
                break;

            case ExprKind.Lit_Blob:
                {

                    byte[] bytes = HexDecode(expr.StrVal ?? "");
                    b.AddOp4(Opcode.Blob, bytes.Length, targetReg, 0,
                             new P4Union { Blob = bytes }, P4Type.Blob);
                    break;
                }

            case ExprKind.Column:
                {

                    if (expr.TableName != null && ctx.Schema.TriggerTableInfo != null)
                    {
                        if (string.Equals(expr.TableName, "NEW", StringComparison.OrdinalIgnoreCase)
                            && ctx.Schema.TriggerNewRow != null)
                        {
                            int ci = ctx.Schema.TriggerTableInfo.ColumnIndex(expr.Name ?? "");
                            if (ci >= 0 && ci < ctx.Schema.TriggerNewRow.Length)
                            {
                                EmitMemLiteral(ctx.Schema.TriggerNewRow[ci], targetReg, b);
                                break;
                            }
                        }
                        if (string.Equals(expr.TableName, "OLD", StringComparison.OrdinalIgnoreCase)
                            && ctx.Schema.TriggerOldRow != null)
                        {
                            int ci = ctx.Schema.TriggerTableInfo.ColumnIndex(expr.Name ?? "");
                            if (ci >= 0 && ci < ctx.Schema.TriggerOldRow.Length)
                            {
                                EmitMemLiteral(ctx.Schema.TriggerOldRow[ci], targetReg, b);
                                break;
                            }
                        }
                    }

                    if (ctx.RowBaseReg >= 0 && ctx.RowTable != null)
                    {
                        if (expr.TableName == null ||
                            string.Equals(expr.TableName, ctx.RowTableName, StringComparison.OrdinalIgnoreCase))
                        {
                            int colIdx2 = ctx.RowTable.ColumnIndex(expr.Name ?? "");
                            if (colIdx2 >= 0)
                            {
                                b.AddOp2(Opcode.SCopy, ctx.RowBaseReg + colIdx2, targetReg);
                                break;
                            }
                        }
                    }
                    var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
                    if (colInfo?.IsGenerated == true && !colInfo.IsStored && colInfo.GeneratedExpr != null)
                    {
                        Compile(colInfo.GeneratedExpr, targetReg, ctx);
                    }
                    else
                    {
                        b.AddOp3(Opcode.Column, cursor, col, targetReg);
                        if (colInfo?.DefaultExpr != null && !(colInfo.IsGenerated))
                        {
                            int skipDefault = b.AddOp2(Opcode.NotNull, targetReg, 0);
                            Compile(colInfo.DefaultExpr, targetReg, ctx);
                            b.JumpHere(skipDefault);
                        }
                    }
                    break;
                }

            case ExprKind.Rowid:
                {
                    int cursor = ctx.Tables.Count > 0 ? ctx.Tables[0].Cursor : 0;
                    b.AddOp2(Opcode.Rowid, cursor, targetReg);
                    break;
                }

            case ExprKind.Variable:
                {
                    int varNum = expr.VarNumber;

                    var vdbe = ctx.Builder.Vdbe;
                    if (varNum > vdbe.NVar)
                    {
                        vdbe.NVar = varNum;
                        if (vdbe.AVar.Length < varNum)
                        {
                            var newAVar = new Mem[varNum + 4];
                            vdbe.AVar.CopyTo(newAVar, 0);
                            for (int i = vdbe.AVar.Length; i < newAVar.Length; i++)
                                newAVar[i] = new Mem();
                            vdbe.AVar = newAVar;
                        }
                    }
                    b.AddOp2(Opcode.Variable, varNum, targetReg);
                    break;
                }

            case ExprKind.Unary:
                {
                    int r1 = ctx.AllocTemp();
                    Compile(expr.Args![0], r1, ctx);
                    switch (expr.Name)
                    {
                        case "-": b.AddOp2(Opcode.Negative, r1, targetReg); break;
                        case "NOT": b.AddOp2(Opcode.Not, r1, targetReg); break;
                        case "~": b.AddOp2(Opcode.BitNot, r1, targetReg); break;
                        default: b.AddOp2(Opcode.SCopy, r1, targetReg); break;
                    }
                    break;
                }

            case ExprKind.Binary:
                CompileBinary(expr, targetReg, ctx);
                break;

            case ExprKind.Between:
                {

                    var x = expr.Args![0];
                    var lo = expr.Args[1];
                    var hi = expr.Args[2];
                    var geExpr = new Expr { Kind = ExprKind.Binary, Name = ">=", Args = new List<Expr> { x, lo } };
                    var leExpr = new Expr { Kind = ExprKind.Binary, Name = "<=", Args = new List<Expr> { x, hi } };
                    var andExpr = new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { geExpr, leExpr } };
                    if (expr.Negated)
                        andExpr = new Expr { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { andExpr } };
                    Compile(andExpr, targetReg, ctx);
                    break;
                }

            case ExprKind.In_List:
                {

                    int nVals = expr.Args!.Count - 1;
                    bool allConst = nVals >= 4;
                    if (allConst)
                    {
                        for (int i = 1; i <= nVals; i++)
                        {
                            if (!IsCompileTimeConst(expr.Args[i])) { allConst = false; break; }
                        }
                    }

                    if (allConst)
                    {
                        int setReg = ctx.AllocTemp();
                        int valReg = ctx.AllocTemp();
                        int skipBuild = b.MakeLabel();
                        b.AddOp2(Opcode.NotNull, setReg, skipBuild);
                        for (int i = 1; i <= nVals; i++)
                        {
                            Compile(expr.Args[i], valReg, ctx);
                            b.AddOp3(Opcode.EphAdd, setReg, 0, valReg);
                        }
                        b.AddOp2(Opcode.Integer, 1, setReg);
                        b.ResolveLabel(skipBuild);

                        int lhsReg = ctx.AllocTemp();
                        Compile(expr.Args[0], lhsReg, ctx);
                        int foundLabel = b.MakeLabel();
                        int endLabel = b.MakeLabel();
                        b.AddOp3(Opcode.EphHas, setReg, foundLabel, lhsReg);
                        b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                        b.AddOp2(Opcode.Goto, 0, endLabel);
                        b.ResolveLabel(foundLabel);
                        b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                        b.ResolveLabel(endLabel);
                        break;
                    }

                    int lhsReg2 = ctx.AllocTemp();
                    Compile(expr.Args[0], lhsReg2, ctx);

                    int foundLabel2 = b.MakeLabel();
                    int endLabel2 = b.MakeLabel();

                    for (int i = 1; i < expr.Args.Count; i++)
                    {
                        int valReg = ctx.AllocTemp();
                        Compile(expr.Args[i], valReg, ctx);
                        b.AddOp3(Opcode.Eq, lhsReg2, foundLabel2, valReg);
                    }

                    b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel2);
                    b.ResolveLabel(foundLabel2);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                    b.ResolveLabel(endLabel2);
                    break;
                }

            case ExprKind.In_Select:
                {

                    int setReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, setReg);
                    string inSql = ctx.CtePrefix + StatementSerializer.SelectToSql(expr.SubSelect!);
                    b.AddOp4Str(Opcode.SubQueryEval, setReg, 4, 0, inSql);

                    int lhsReg = ctx.AllocTemp();
                    Compile(expr.Args![0], lhsReg, ctx);

                    int foundLabel = b.MakeLabel();
                    int endLabel = b.MakeLabel();
                    b.AddOp3(Opcode.EphHas, setReg, foundLabel, lhsReg);

                    b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel);
                    b.ResolveLabel(foundLabel);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                    b.ResolveLabel(endLabel);
                    break;
                }

            case ExprKind.Like:
            case ExprKind.Glob:
            case ExprKind.Regexp:
                {
                    string fn = expr.Kind == ExprKind.Like ? "LIKE" :
                                expr.Kind == ExprKind.Glob ? "GLOB" : "REGEXP";
                    int nArgs = expr.Args?.Count ?? 0;
                    int baseR = ctx.AllocTemp(nArgs);
                    var compiledArgs = expr.Args!;
                    if (nArgs >= 2)
                    {
                        Compile(compiledArgs[1], baseR + 0, ctx);
                        Compile(compiledArgs[0], baseR + 1, ctx);
                        for (int i = 2; i < nArgs; i++)
                            Compile(compiledArgs[i], baseR + i, ctx);
                    }
                    else
                    {
                        for (int i = 0; i < nArgs; i++)
                            Compile(compiledArgs[i], baseR + i, ctx);
                    }
                    b.AddOp4Str(Opcode.Function, nArgs, baseR, targetReg, fn);
                    if (expr.Negated)
                    {
                        int r2 = ctx.AllocTemp();
                        b.AddOp2(Opcode.SCopy, targetReg, r2);
                        b.AddOp2(Opcode.Not, r2, targetReg);
                    }
                    break;
                }

            case ExprKind.Case:
                CompileCase(expr, targetReg, ctx);
                break;

            case ExprKind.Cast:
                {
                    int r1 = ctx.AllocTemp();
                    Compile(expr.Args![0], r1, ctx);

                    string aff = TypeNameToAffinity(expr.CastType ?? "TEXT");
                    b.AddOp4Str(Opcode.Cast, r1, targetReg, 0, aff);
                    break;
                }

            case ExprKind.Function:
                {

                    if (expr.Over != null && ctx.WindowCounterReg >= 0 &&
                        string.Equals(expr.Name, "ROW_NUMBER", StringComparison.OrdinalIgnoreCase))
                    {
                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, targetReg);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowRankReg >= 0 &&
                        string.Equals(expr.Name, "RANK", StringComparison.OrdinalIgnoreCase))
                    {
                        b.AddOp2(Opcode.SCopy, ctx.WindowRankReg, targetReg);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowDenseRankReg >= 0 &&
                        string.Equals(expr.Name, "DENSE_RANK", StringComparison.OrdinalIgnoreCase))
                    {
                        b.AddOp2(Opcode.SCopy, ctx.WindowDenseRankReg, targetReg);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowSorterCur >= 0 &&
                        string.Equals(expr.Name, "LAG", StringComparison.OrdinalIgnoreCase) &&
                        ctx.WindowLagLeadSorterCols?.TryGetValue(expr, out int lagColOff) == true)
                    {
                        int offset = 1;
                        if (expr.Args?.Count >= 2 && expr.Args[1].Kind == ExprKind.Lit_Int)
                            offset = (int)expr.Args[1].IntVal;
                        int idxReg = ctx.AllocTemp();
                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, idxReg);

                        b.AddOp2(Opcode.AddImm, idxReg, -(offset + 1));
                        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, lagColOff);
                        if (expr.Args?.Count >= 3)
                        {
                            int skipLag = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, targetReg, skipLag);
                            Compile(expr.Args[2], targetReg, ctx);
                            b.ResolveLabel(skipLag);
                        }
                        break;
                    }

                    if (expr.Over != null && ctx.WindowSorterCur >= 0 &&
                        string.Equals(expr.Name, "LEAD", StringComparison.OrdinalIgnoreCase) &&
                        ctx.WindowLagLeadSorterCols?.TryGetValue(expr, out int leadColOff) == true)
                    {
                        int offset = 1;
                        if (expr.Args?.Count >= 2 && expr.Args[1].Kind == ExprKind.Lit_Int)
                            offset = (int)expr.Args[1].IntVal;
                        int idxReg = ctx.AllocTemp();
                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, idxReg);

                        b.AddOp2(Opcode.AddImm, idxReg, offset - 1);
                        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, leadColOff);
                        if (expr.Args?.Count >= 3)
                        {
                            int skipLead = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, targetReg, skipLead);
                            Compile(expr.Args[2], targetReg, ctx);
                            b.ResolveLabel(skipLead);
                        }
                        break;
                    }

                    if (expr.Over != null && ctx.WindowAggRegs != null &&
                        ctx.WindowAggRegs.TryGetValue(expr, out int aggReg))
                    {
                        string fnUp = (expr.Name ?? "").ToUpperInvariant();
                        if (fnUp == "AVG")
                        {

                            int sumR = aggReg;
                            int cntR = aggReg + 1;
                            int doneL = b.MakeLabel();
                            int zeroL = b.MakeLabel();
                            b.AddOp2(Opcode.Integer, 0, targetReg);
                            b.AddOp3(Opcode.Eq, cntR, doneL, targetReg);
                            b.AddOp3(Opcode.Divide, sumR, cntR, targetReg);
                            b.ResolveLabel(doneL);
                            _ = zeroL;
                        }
                        else
                        {
                            b.AddOp2(Opcode.SCopy, aggReg, targetReg);
                        }
                        break;
                    }

                    if (expr.Over != null && ctx.WindowSorterCur >= 0 &&
                        string.Equals(expr.Name, "FIRST_VALUE", StringComparison.OrdinalIgnoreCase) &&
                        ctx.WindowFirstLastNthSorterCols?.TryGetValue(expr, out int fvColOff) == true)
                    {
                        int idxReg = ctx.AllocTemp();
                        if (ctx.WindowPartStartReg >= 0)
                            b.AddOp2(Opcode.SCopy, ctx.WindowPartStartReg, idxReg);
                        else
                            b.AddOp2(Opcode.Integer, 0, idxReg);
                        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, fvColOff);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowSorterCur >= 0 &&
                        string.Equals(expr.Name, "LAST_VALUE", StringComparison.OrdinalIgnoreCase) &&
                        ctx.WindowFirstLastNthSorterCols?.TryGetValue(expr, out int lvColOff) == true)
                    {
                        int idxReg = ctx.AllocTemp();

                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, idxReg);
                        b.AddOp2(Opcode.AddImm, idxReg, -1);
                        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, lvColOff);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowSorterCur >= 0 &&
                        string.Equals(expr.Name, "NTH_VALUE", StringComparison.OrdinalIgnoreCase) &&
                        ctx.WindowFirstLastNthSorterCols?.TryGetValue(expr, out int nthColOff) == true)
                    {
                        int idxReg = ctx.AllocTemp();

                        if (expr.Args?.Count >= 2 && expr.Args[1].Kind == ExprKind.Lit_Int)
                        {
                            var n = (int)Math.Max(1, expr.Args[1].IntVal);
                            b.AddOp2(Opcode.Integer, n - 1, idxReg);
                        }
                        else
                        {

                            Compile(expr.Args![1], idxReg, ctx);
                            b.AddOp2(Opcode.AddImm, idxReg, -1);
                        }
                        b.AddOp4Int(Opcode.SorterRow, ctx.WindowSorterCur, idxReg, targetReg, nthColOff);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowCounterReg >= 0 && ctx.WindowTotalRowsReg >= 0 &&
                        string.Equals(expr.Name, "NTILE", StringComparison.OrdinalIgnoreCase))
                    {
                        int nTileReg = ctx.AllocTemp();
                        int iRowReg = ctx.AllocTemp();
                        int nSizeReg = ctx.AllocTemp();
                        int nLargeReg = ctx.AllocTemp();
                        int iSmallReg = ctx.AllocTemp();
                        int tReg = ctx.AllocTemp();
                        int zeroReg = ctx.AllocTemp();

                        if (expr.Args?.Count >= 1 && expr.Args[0].Kind == ExprKind.Lit_Int)
                            b.AddOp2(Opcode.Integer, (int)expr.Args[0].IntVal, nTileReg);
                        else
                            Compile(expr.Args![0], nTileReg, ctx);

                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, iRowReg);
                        b.AddOp2(Opcode.AddImm, iRowReg, -1);

                        b.AddOp3(Opcode.Divide, ctx.WindowTotalRowsReg, nTileReg, nSizeReg);

                        int ntileDoneLabel = b.MakeLabel();
                        int ntileSmallLabel = b.MakeLabel();
                        b.AddOp2(Opcode.Integer, 0, zeroReg);
                        b.AddOp2(Opcode.SCopy, ctx.WindowCounterReg, targetReg);
                        b.AddOp3(Opcode.Eq, nSizeReg, ntileDoneLabel, zeroReg);

                        b.AddOp3(Opcode.Multiply, nTileReg, nSizeReg, tReg);
                        b.AddOp3(Opcode.Subtract, ctx.WindowTotalRowsReg, tReg, nLargeReg);

                        b.AddOp2(Opcode.SCopy, nSizeReg, tReg);
                        b.AddOp2(Opcode.AddImm, tReg, 1);
                        b.AddOp3(Opcode.Multiply, nLargeReg, tReg, iSmallReg);

                        b.AddOp3(Opcode.Lt, iRowReg, ntileSmallLabel, iSmallReg);

                        b.AddOp3(Opcode.Subtract, iRowReg, iSmallReg, tReg);
                        b.AddOp3(Opcode.Divide, tReg, nSizeReg, tReg);
                        b.AddOp3(Opcode.Add, nLargeReg, tReg, targetReg);
                        b.AddOp2(Opcode.AddImm, targetReg, 1);
                        b.AddOp2(Opcode.Goto, 0, ntileDoneLabel);

                        b.ResolveLabel(ntileSmallLabel);
                        b.AddOp2(Opcode.SCopy, nSizeReg, tReg);
                        b.AddOp2(Opcode.AddImm, tReg, 1);
                        b.AddOp3(Opcode.Divide, iRowReg, tReg, targetReg);
                        b.AddOp2(Opcode.AddImm, targetReg, 1);

                        b.ResolveLabel(ntileDoneLabel);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowCounterReg >= 0 && ctx.WindowTotalRowsReg >= 0 &&
                        string.Equals(expr.Name, "CUME_DIST", StringComparison.OrdinalIgnoreCase))
                    {
                        int oneRealR = ctx.AllocTemp();
                        int realCntReg = ctx.AllocTemp();
                        b.AddOp4(Opcode.Real, 0, oneRealR, 0, new P4Union { R = 1.0 }, P4Type.Real);

                        int numeratorReg = ctx.WindowCumeDistNumReg >= 0
                            ? ctx.WindowCumeDistNumReg
                            : ctx.WindowCounterReg;
                        b.AddOp3(Opcode.Multiply, numeratorReg, oneRealR, realCntReg);
                        b.AddOp3(Opcode.Divide, realCntReg, ctx.WindowTotalRowsReg, targetReg);
                        break;
                    }

                    if (expr.Over != null && ctx.WindowRankReg >= 0 && ctx.WindowTotalRowsReg >= 0 &&
                        string.Equals(expr.Name, "PERCENT_RANK", StringComparison.OrdinalIgnoreCase))
                    {

                        int denomReg = ctx.AllocTemp();
                        int realNumR = ctx.AllocTemp();
                        int oneRealR2 = ctx.AllocTemp();
                        int doneL = b.MakeLabel();

                        b.AddOp2(Opcode.SCopy, ctx.WindowTotalRowsReg, denomReg);
                        b.AddOp2(Opcode.AddImm, denomReg, -1);

                        b.AddOp4(Opcode.Real, 0, targetReg, 0, new P4Union { R = 0.0 }, P4Type.Real);
                        b.AddOp3(Opcode.Le, denomReg, doneL, targetReg);

                        b.AddOp4(Opcode.Real, 0, oneRealR2, 0, new P4Union { R = 1.0 }, P4Type.Real);
                        b.AddOp2(Opcode.SCopy, ctx.WindowRankReg, realNumR);
                        b.AddOp2(Opcode.AddImm, realNumR, -1);
                        b.AddOp3(Opcode.Multiply, realNumR, oneRealR2, realNumR);

                        b.AddOp3(Opcode.Divide, realNumR, denomReg, targetReg);
                        b.ResolveLabel(doneL);
                        break;
                    }

                    int nArgs = expr.Args?.Count ?? 0;
                    int baseR = nArgs > 0 ? ctx.AllocTemp(nArgs) : 0;
                    for (int i = 0; i < nArgs; i++)
                        Compile(expr.Args![i], baseR + i, ctx);
                    b.AddOp4Str(Opcode.Function, nArgs, nArgs > 0 ? baseR : 0, targetReg,
                                expr.Name ?? "");
                    break;
                }

            case ExprKind.IsNull:
                {
                    int r1 = ctx.AllocTemp();
                    Compile(expr.Args![0], r1, ctx);
                    int trueL = b.MakeLabel();
                    int doneL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, r1, trueL);
                    b.AddOp2(Opcode.Integer, 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, doneL);
                    b.ResolveLabel(trueL);
                    b.AddOp2(Opcode.Integer, 1, targetReg);
                    b.ResolveLabel(doneL);
                    break;
                }

            case ExprKind.IsNotNull:
                {
                    int r1 = ctx.AllocTemp();
                    Compile(expr.Args![0], r1, ctx);
                    int trueL = b.MakeLabel();
                    int doneL = b.MakeLabel();
                    b.AddOp2(Opcode.NotNull, r1, trueL);
                    b.AddOp2(Opcode.Integer, 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, doneL);
                    b.ResolveLabel(trueL);
                    b.AddOp2(Opcode.Integer, 1, targetReg);
                    b.ResolveLabel(doneL);
                    break;
                }

            case ExprKind.Subquery:
                {

                    string scalarSql = ctx.CtePrefix + StatementSerializer.SelectToSql(expr.SubSelect!);
                    b.AddOp4Str(Opcode.SubQueryEval, targetReg, 2, 0, scalarSql);
                    break;
                }

            case ExprKind.Exists:
                {
                    var innerSel = expr.SubSelect!;
                    bool inlined = TryCompileExistsInline(innerSel, expr.Negated, targetReg, ctx);
                    if (!inlined)
                    {

                        string existsSql = ctx.CtePrefix + StatementSerializer.SelectToSql(innerSel);
                        b.AddOp4Str(Opcode.SubQueryEval, targetReg, 3, 0, existsSql);
                        if (expr.Negated)
                        {
                            int tmpReg = ctx.AllocTemp();
                            b.AddOp2(Opcode.SCopy, targetReg, tmpReg);
                            b.AddOp2(Opcode.Not, tmpReg, targetReg);
                        }
                    }
                    break;
                }

            case ExprKind.Star:

                b.AddOp2(Opcode.Null, 0, targetReg);
                break;

            case ExprKind.Raise:

                int raiseCode = expr.RaiseHow switch
                {
                    RaiseType.Ignore => 0,
                    RaiseType.Rollback => 1,
                    RaiseType.Abort => 2,
                    RaiseType.Fail => 3,
                    _ => 2
                };
                b.AddOp4Str(Opcode.Halt, raiseCode, 0, 0, expr.StrVal ?? "");
                b.AddOp2(Opcode.Null, 0, targetReg);
                break;

            default:
                b.AddOp2(Opcode.Null, 0, targetReg);
                break;
        }

        return targetReg;
    }

    private static void CompileBinary(Expr expr, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        var op = expr.Name ?? "";
        var lhs = expr.Args![0];
        var rhs = expr.Args[1];

        if (op == "AND" || op == "OR")
        {
            int r1 = ctx.AllocTemp();
            int r2 = ctx.AllocTemp();
            Compile(lhs, r1, ctx);
            Compile(rhs, r2, ctx);
            b.AddOp3(op == "AND" ? Opcode.And : Opcode.Or, r1, r2, targetReg);
            return;
        }

        int lReg = ctx.AllocTemp();
        int rReg = ctx.AllocTemp();
        Compile(lhs, lReg, ctx);
        Compile(rhs, rReg, ctx);

        string? lColl = GetCollation(lhs, ctx);
        string? rColl = GetCollation(rhs, ctx);
        if (string.Equals(lColl, "NOCASE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rColl, "NOCASE", StringComparison.OrdinalIgnoreCase))
        {
            b.AddOp4Str(Opcode.Function, 1, lReg, lReg, "lower");
            b.AddOp4Str(Opcode.Function, 1, rReg, rReg, "lower");
        }

        switch (op)
        {

            case "+": b.AddOp3(Opcode.Add, lReg, rReg, targetReg); break;
            case "-": b.AddOp3(Opcode.Subtract, lReg, rReg, targetReg); break;
            case "*": b.AddOp3(Opcode.Multiply, lReg, rReg, targetReg); break;
            case "/": b.AddOp3(Opcode.Divide, lReg, rReg, targetReg); break;
            case "%": b.AddOp3(Opcode.Remainder, lReg, rReg, targetReg); break;
            case "||": b.AddOp3(Opcode.Concat, lReg, rReg, targetReg); break;

            case "&": b.AddOp3(Opcode.BitAnd, lReg, rReg, targetReg); break;
            case "|": b.AddOp3(Opcode.BitOr, lReg, rReg, targetReg); break;
            case "<<": b.AddOp3(Opcode.ShiftLeft, lReg, rReg, targetReg); break;
            case ">>": b.AddOp3(Opcode.ShiftRight, lReg, rReg, targetReg); break;

            case "=":
            case "==":
                EmitComparison(Opcode.Eq, lReg, rReg, targetReg, ctx); break;
            case "!=":
            case "<>":
                EmitComparison(Opcode.Ne, lReg, rReg, targetReg, ctx); break;
            case "<":
                EmitComparison(Opcode.Lt, lReg, rReg, targetReg, ctx); break;
            case "<=":
                EmitComparison(Opcode.Le, lReg, rReg, targetReg, ctx); break;
            case ">":
                EmitComparison(Opcode.Gt, lReg, rReg, targetReg, ctx); break;
            case ">=":
                EmitComparison(Opcode.Ge, lReg, rReg, targetReg, ctx); break;

            case "IS":
                EmitIsComparison(false, lReg, rReg, targetReg, ctx); break;
            case "IS NOT":
                EmitIsComparison(true, lReg, rReg, targetReg, ctx); break;

            case "->":
                b.AddOp4Str(Opcode.Function, 2, lReg, targetReg, "json_extract_json");
                break;
            case "->>":
                b.AddOp4Str(Opcode.Function, 2, lReg, targetReg, "json_extract");
                break;

            case "MATCH":
                {
                    string? ftsTableName = null;
                    int ftsCursor = -1;
                    if (lhs.Kind == ExprKind.Column)
                    {
                        foreach (var (alias, ti, cur) in ctx.Tables)
                        {
                            bool nameMatch = string.Equals(ti.Name, lhs.Name, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(alias, lhs.Name, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(ti.Name, lhs.TableName, StringComparison.OrdinalIgnoreCase);
                            if (nameMatch && ti.IsFts5)
                            { ftsTableName = ti.Name; ftsCursor = cur; break; }
                        }
                    }
                    if (ftsTableName != null)
                    {
                        int argsBase = ctx.AllocTemp(3);
                        b.AddOp4Str(Opcode.String8, 0, argsBase, 0, ftsTableName);
                        b.AddOp2(Opcode.Rowid, ftsCursor, argsBase + 1);
                        b.AddOp2(Opcode.SCopy, rReg, argsBase + 2);
                        b.AddOp4Str(Opcode.Function, 3, argsBase, targetReg, "fts_match");
                    }
                    else
                        b.AddOp2(Opcode.Integer, 1, targetReg);
                    break;
                }

            default:
                b.AddOp2(Opcode.Null, 0, targetReg);
                break;
        }
    }

    private static void EmitComparison(Opcode cmpOp, int lReg, int rReg, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        int trueL = b.MakeLabel();
        int doneL = b.MakeLabel();

        b.AddOp3(cmpOp, lReg, trueL, rReg);
        b.AddOp2(Opcode.Integer, 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);
        b.ResolveLabel(trueL);
        b.AddOp2(Opcode.Integer, 1, targetReg);
        b.ResolveLabel(doneL);
    }

    private static void EmitIsComparison(bool isNot, int lReg, int rReg, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        int lNullL = b.MakeLabel();
        int oneNullL = b.MakeLabel();
        int sameL = b.MakeLabel();
        int doneL = b.MakeLabel();

        b.AddOp2(Opcode.IsNull, lReg, lNullL);

        b.AddOp2(Opcode.IsNull, rReg, oneNullL);

        b.AddOp3(Opcode.Eq, lReg, sameL, rReg);

        b.ResolveLabel(oneNullL);
        b.AddOp2(Opcode.Integer, isNot ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);

        b.ResolveLabel(lNullL);
        b.AddOp2(Opcode.IsNull, rReg, sameL);

        b.AddOp2(Opcode.Integer, isNot ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, doneL);

        b.ResolveLabel(sameL);
        b.AddOp2(Opcode.Integer, isNot ? 0 : 1, targetReg);
        b.ResolveLabel(doneL);
    }

    private static void CompileCase(Expr expr, int targetReg, CompileContext ctx)
    {
        var b = ctx.Builder;
        var args = expr.Args ?? new List<Expr>();
        int doneL = b.MakeLabel();


        int condReg = -1;
        if (expr.LeftExpr != null)
        {
            condReg = ctx.AllocTemp();
            Compile(expr.LeftExpr, condReg, ctx);
        }



        bool hasElse = args.Count % 2 == 1;
        int nPairs = hasElse ? args.Count - 1 : args.Count;

        for (int i = 0; i < nPairs; i += 2)
        {
            int whenReg = ctx.AllocTemp();
            Compile(args[i], whenReg, ctx);

            int nextCaseL = b.MakeLabel();

            if (condReg >= 0)
                b.AddOp3(Opcode.Ne, condReg, nextCaseL, whenReg);
            else
                b.AddOp2(Opcode.IfNot, whenReg, nextCaseL);

            Compile(args[i + 1], targetReg, ctx);
            b.AddOp2(Opcode.Goto, 0, doneL);
            b.ResolveLabel(nextCaseL);
        }

        if (hasElse)
            Compile(args[args.Count - 1], targetReg, ctx);
        else
            b.AddOp2(Opcode.Null, 0, targetReg);

        b.ResolveLabel(doneL);
    }

    private static void EmitMemLiteral(Mem m, int targetReg, VdbeBuilder b)
    {
        if ((m.Flags & MemFlags.Null) != 0)
        {
            b.AddOp2(Opcode.Null, 0, targetReg);
        }
        else if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (m.I >= int.MinValue && m.I <= int.MaxValue)
                b.AddOp2(Opcode.Integer, (int)m.I, targetReg);
            else
                b.AddOp4(Opcode.Int64, 0, targetReg, 0, new P4Union { I64 = m.I }, P4Type.Int64);
        }
        else if ((m.Flags & MemFlags.Real) != 0)
        {
            b.AddOp4(Opcode.Real, 0, targetReg, 0, new P4Union { R = m.R }, P4Type.Real);
        }
        else if ((m.Flags & MemFlags.Str) != 0)
        {
            string s = m.Z != null ? System.Text.Encoding.UTF8.GetString(m.Z, 0, m.N) : string.Empty;
            b.AddOp4Str(Opcode.String8, 0, targetReg, 0, s);
        }
        else if ((m.Flags & MemFlags.Blob) != 0)
        {
            byte[] bytes = m.Z != null ? m.Z[..m.N] : Array.Empty<byte>();
            b.AddOp4(Opcode.Blob, bytes.Length, targetReg, 0, new P4Union { Blob = bytes }, P4Type.Blob);
        }
        else
        {
            b.AddOp2(Opcode.Null, 0, targetReg);
        }
    }

    private static string? GetCollation(Expr e, CompileContext ctx)
    {
        if (e.Collation != null) return e.Collation;
        if (e.Kind == ExprKind.Column)
        {
            foreach (var (_, table, _) in ctx.Tables)
            {
                int col = table.ColumnIndex(e.Name ?? "");
                if (col >= 0) return table.Columns[col].Collation;
            }
        }
        return null;
    }

    internal static string? GetOrderByCollation(Expr e, CompileContext ctx) => GetCollation(e, ctx);

    private static string TypeNameToAffinity(string typeName) =>
        typeName.ToUpperInvariant() switch
        {
            "INTEGER" or "INT" or "TINYINT" or "SMALLINT" or "MEDIUMINT" or
            "BIGINT" or "INT2" or "INT8" => "D",
            "REAL" or "DOUBLE" or "FLOAT" or "NUMERIC" or "DECIMAL" => "E",
            "TEXT" or "CLOB" or "VARCHAR" or "CHAR" or "NCHAR" or
            "NVARCHAR" or "CHARACTER" => "B",
            "BLOB" or "NONE" => "A",
            _ => "B",
        };

    private static byte[] HexDecode(string hex)
    {
        if (hex.Length % 2 != 0) hex = "0" + hex;
        var result = new byte[hex.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return result;
    }

    private static bool TryCompileExistsInline(Select innerSel, bool negated, int targetReg, CompileContext ctx)
    {

        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;

        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;

        var b = ctx.Builder;
        string innerAlias = fromItem.Alias ?? fromItem.TableName;

        int innerCursor = b.NextCursorSlot;
        b.AllocCursor(innerCursor + 1);
        b.AddOp3(Opcode.OpenRead, innerCursor, innerTable.RootPage, 0);

        ctx.Tables.Add((innerAlias, innerTable, innerCursor));

        int foundLabel = b.MakeLabel();
        int notFoundLabel = b.MakeLabel();
        int endLabel = b.MakeLabel();

        if (innerSel.Where != null)
        {
            var conjuncts = new List<Expr>();
            CollectAndConjuncts(innerSel.Where, conjuncts);

            foreach (var conj in conjuncts)
            {
                if (TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr)
                    && innerCol == innerTable.PkColumnIndex
                    && innerTable.PkColumnIndex >= 0
                    && !innerTable.WithoutRowid)
                {
                    int keyReg = ctx.AllocTemp();
                    Compile(outerExpr!, keyReg, ctx);
                    b.AddOp2(Opcode.MustBeInt, keyReg, notFoundLabel);
                    b.AddOp3(Opcode.NotExists, innerCursor, notFoundLabel, keyReg);
                    EmitResidualWhereCheck(conjuncts, conj, notFoundLabel, ctx);
                    b.AddOp2(Opcode.Goto, 0, foundLabel);
                    goto emitTail;
                }
            }

            foreach (var conj in conjuncts)
            {
                if (!TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr))
                    continue;

                IndexInfo? matchIdx = null;
                foreach (var idx in ctx.Schema.IndexesForTable(innerTable.Name))
                {
                    if (idx.WhereExpr != null) continue;
                    if (idx.ColumnIndexes.Count >= 1 && idx.ColumnIndexes[0] == innerCol)
                    {
                        matchIdx = idx; break;
                    }
                }
                if (matchIdx == null) continue;

                int idxCsr = b.NextCursorSlot;
                b.AllocCursor(idxCsr + 1);
                b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, matchIdx.Name);

                int keyReg = ctx.AllocTemp(1);
                Compile(outerExpr!, keyReg, ctx);
                b.AddOp4Int(Opcode.SeekGE, idxCsr, notFoundLabel, keyReg, 1);

                int idxLoopTop = b.Vdbe.NOp;
                int idxSkipL = b.MakeLabel();
                b.AddOp4Int(Opcode.IdxGT, idxCsr, notFoundLabel, keyReg, 1);

                int rowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, idxCsr, rowidReg);
                b.AddOp3(Opcode.NotExists, innerCursor, idxSkipL, rowidReg);

                EmitResidualWhereCheck(conjuncts, conj, idxSkipL, ctx);
                b.AddOp2(Opcode.Goto, 0, foundLabel);

                b.ResolveLabel(idxSkipL);
                b.AddOp2(Opcode.Next, idxCsr, idxLoopTop);
                b.AddOp2(Opcode.Goto, 0, notFoundLabel);
                goto emitTail;
            }
        }

        b.AddOp2(Opcode.Rewind, innerCursor, notFoundLabel);
        {
            int loopTop = b.Vdbe.NOp;
            if (innerSel.Where != null)
            {
                int condReg = ctx.AllocTemp();
                Compile(innerSel.Where, condReg, ctx);
                b.AddOp3(Opcode.If, condReg, foundLabel, 0);
            }
            else
            {
                b.AddOp2(Opcode.Goto, 0, foundLabel);
            }
            b.AddOp2(Opcode.Next, innerCursor, loopTop);
        }

    emitTail:
        b.ResolveLabel(notFoundLabel);
        b.AddOp2(Opcode.Integer, negated ? 1 : 0, targetReg);
        b.AddOp2(Opcode.Goto, 0, endLabel);

        b.ResolveLabel(foundLabel);
        b.AddOp2(Opcode.Integer, negated ? 0 : 1, targetReg);

        b.ResolveLabel(endLabel);

        ctx.Tables.RemoveAt(ctx.Tables.Count - 1);
        return true;
    }

    private static int endLabelDispatch(int foundLabel) => foundLabel;

    private static void CollectAndConjuncts(Expr e, List<Expr> sink)
    {
        if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
            && e.Args != null && e.Args.Count == 2)
        {
            CollectAndConjuncts(e.Args[0], sink);
            CollectAndConjuncts(e.Args[1], sink);
        }
        else
        {
            sink.Add(e);
        }
    }

    private static bool TryExtractInnerEqOuter(Expr conj, string innerAlias, TableInfo innerTable,
        CompileContext ctx, out int innerCol, out Expr? outerExpr)
    {
        innerCol = -1; outerExpr = null;
        if (conj.Kind != ExprKind.Binary || conj.Name != "=" || conj.Args == null || conj.Args.Count != 2)
            return false;
        var lhs = conj.Args[0];
        var rhs = conj.Args[1];
        if (TryAsInnerCol(lhs, innerAlias, innerTable, out var col1) && !ReferencesInner(rhs, innerAlias, innerTable))
        { innerCol = col1; outerExpr = rhs; return true; }
        if (TryAsInnerCol(rhs, innerAlias, innerTable, out var col2) && !ReferencesInner(lhs, innerAlias, innerTable))
        { innerCol = col2; outerExpr = lhs; return true; }
        return false;
    }

    private static bool TryAsInnerCol(Expr e, string innerAlias, TableInfo innerTable, out int colIdx)
    {
        colIdx = -1;
        if (e.Kind != ExprKind.Column) return false;
        if (e.TableName != null
            && !string.Equals(e.TableName, innerAlias, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(e.TableName, innerTable.Name, StringComparison.OrdinalIgnoreCase))
            return false;
        if (e.Name == null) return false;
        int idx = innerTable.ColumnIndex(e.Name);
        if (idx < 0) return false;
        colIdx = idx;
        return true;
    }

    private static bool ReferencesInner(Expr e, string innerAlias, TableInfo innerTable)
    {
        if (e.Kind == ExprKind.Column)
        {
            if (e.TableName == null)
            {
                if (innerTable.ColumnIndex(e.Name ?? "") >= 0) return true;
                return false;
            }
            return string.Equals(e.TableName, innerAlias, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.TableName, innerTable.Name, StringComparison.OrdinalIgnoreCase);
        }
        if (e.Args != null) foreach (var a in e.Args) if (ReferencesInner(a, innerAlias, innerTable)) return true;
        if (e.LeftExpr != null && ReferencesInner(e.LeftExpr, innerAlias, innerTable)) return true;
        if (e.SubSelect != null) return true;
        return false;
    }

    private static void EmitResidualWhereCheck(List<Expr> conjuncts, Expr consumed, int failLabel, CompileContext ctx)
    {
        var b = ctx.Builder;
        foreach (var c in conjuncts)
        {
            if (ReferenceEquals(c, consumed)) continue;
            int r = ctx.AllocTemp();
            Compile(c, r, ctx);
            b.AddOp2(Opcode.IfNot, r, failLabel);
        }
    }
}

public partial class CompileContext
{
    public HashJoinCompilationState? HashJoinState { get; set; }

    public void InitializeHashJoinState()
    {
        HashJoinState = new HashJoinCompilationState
        {
            TablePool = new HashJoinTablePool(50)
        };
    }

    public void RegisterHashJoin(
        int joinIndex,
        int innerCursor,
        List<Expr> outerKeys,
        List<Expr> innerKeys)
    {
        HashJoinState ??= new HashJoinCompilationState();

        int hashTableReg = AllocTemp();
        int keyReg = AllocTemp();

        HashJoinState.HashJoins[joinIndex] = new HashJoinInfo
        {
            JoinIndex = joinIndex,
            InnerCursor = innerCursor,
            HashTableReg = hashTableReg,
            KeyReg = keyReg,
            OuterKeyExprs = outerKeys,
            InnerKeyExprs = innerKeys
        };
    }

    public HashJoinInfo? GetHashJoinInfo(int joinIndex)
    {
        return HashJoinState?.HashJoins.TryGetValue(joinIndex, out var info) == true ? info : null;
    }
}


public class HashJoinCompilationState
{
    public Dictionary<int, HashJoinInfo> HashJoins { get; } = new();

    public HashJoinTablePool? TablePool { get; set; }
}

public class HashJoinInfo
{
    public int JoinIndex { get; set; }
    public int InnerCursor { get; set; }
    public int HashTableReg { get; set; }
    public int KeyReg { get; set; }
    public List<Expr> OuterKeyExprs { get; set; } = new();
    public List<Expr> InnerKeyExprs { get; set; } = new();

    public override string ToString() =>
        $"HashJoin(idx={JoinIndex}, keys={OuterKeyExprs.Count}, cursor={InnerCursor})";
}

