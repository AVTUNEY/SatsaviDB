using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal partial class CompileContext
{
    public readonly record struct ColumnReadOverride(int Cursor, int Column, bool IsRowid);

    public VdbeBuilder Builder = null!;
    public DatabaseSchema Schema = null!;
    public List<(string? Alias, TableInfo Table, int Cursor)> Tables = new();
    public Dictionary<(int Cursor, int Column), ColumnReadOverride>? ColumnReadOverrides;

    public (int cursor, int col) ResolveColumn(string? tbl, string colName)
    {
        for (int n = 0; n < Tables.Count; n++)
        {
            var (alias, table, cursor) = Tables[ScopeOrderIndex(n)];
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
        for (int n = 0; n < Tables.Count; n++)
        {
            var (alias, table, cursor) = Tables[ScopeOrderIndex(n)];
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

    public int InlineScopeDepth;

    public static bool IsRowidName(string? name)
        => string.Equals(name, "rowid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "oid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "_rowid_", StringComparison.OrdinalIgnoreCase);

    public bool TryResolveRowidCursor(string? tbl, out int cursor)
    {
        for (int n = 0; n < Tables.Count; n++)
        {
            var (alias, table, candidate) = Tables[ScopeOrderIndex(n)];
            if (tbl != null &&
                !(alias != null && string.Equals(alias, tbl, StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(table.Name, tbl, StringComparison.OrdinalIgnoreCase))
                continue;
            cursor = candidate;
            return true;
        }
        cursor = 0;
        return false;
    }

    private int ScopeOrderIndex(int n)
    {
        int depth = Math.Min(InlineScopeDepth, Tables.Count);
        return n < depth ? Tables.Count - 1 - n : n - depth;
    }

    public void PushInlineScope((string? Alias, TableInfo Table, int Cursor) entry)
    {
        Tables.Add(entry);
        InlineScopeDepth++;
    }

    public void PopInlineScope()
    {
        Tables.RemoveAt(Tables.Count - 1);
        InlineScopeDepth--;
    }

    public int AllocTemp(int n = 1) => Builder.AllocReg(n);

    public Dictionary<string, (int cursor, TableInfo ti)> CteDefs = new(StringComparer.OrdinalIgnoreCase);
    public string CtePrefix = "";
    public List<CteDefinition>? VisibleCtes;
    public int RowBaseReg = -1;
    public TableInfo? RowTable;
    public string? RowTableName;
    public bool RowRequiresQualifier;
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
    public Dictionary<Expr, int>? HavingResultExprMap;
    public Dictionary<Expr, string>? ExprSqlKeyCache;

    public int AllocCursorNum() => NextCursor++;

    public CompileContext(CompileContext parent)
    {
        Builder = parent.Builder;
        Schema = parent.Schema;
        Tables = parent.Tables;
        InlineScopeDepth = parent.InlineScopeDepth;
        CteDefs = parent.CteDefs;
        CtePrefix = parent.CtePrefix;
        VisibleCtes = parent.VisibleCtes;
        RowBaseReg = parent.RowBaseReg;
        RowTable = parent.RowTable;
        RowTableName = parent.RowTableName;
        RowRequiresQualifier = parent.RowRequiresQualifier;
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
        HavingResultMap = parent.HavingResultMap;
        HavingResultExprMap = parent.HavingResultExprMap;
        ExprSqlKeyCache = parent.ExprSqlKeyCache;
        ColumnReadOverrides = parent.ColumnReadOverrides;
    }
    public CompileContext() { }

    public string GetExprSqlKey(Expr expr)
    {
        ExprSqlKeyCache ??= new Dictionary<Expr, string>();
        if (!ExprSqlKeyCache.TryGetValue(expr, out var key))
        {
            key = StatementSerializer.ExprToSql(expr);
            ExprSqlKeyCache[expr] = key;
        }
        return key;
    }
}

internal static partial class ExprCompiler
{
    private static bool TryCompileColumnReadOverride(
        CompileContext ctx,
        int cursor,
        int column,
        int targetReg)
    {
        if (ctx.ColumnReadOverrides == null ||
            !ctx.ColumnReadOverrides.TryGetValue((cursor, column), out var mapped))
        {
            return false;
        }

        if (mapped.IsRowid)
            ctx.Builder.AddOp2(Opcode.IdxRowid, mapped.Cursor, targetReg);
        else
            ctx.Builder.AddOp3(Opcode.Column, mapped.Cursor, mapped.Column, targetReg);
        return true;
    }
}

internal static partial class ExprCompiler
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

        if (ctx.HavingResultMap != null || ctx.HavingResultExprMap != null)
        {
            if (ctx.HavingResultExprMap != null &&
                ctx.HavingResultExprMap.TryGetValue(expr, out int precompReg))
            {
                b.AddOp2(Opcode.SCopy, precompReg, targetReg);
                return targetReg;
            }

            if (ctx.HavingResultMap != null)
            {
                string key = ctx.GetExprSqlKey(expr);
                if (ctx.HavingResultMap.TryGetValue(key, out precompReg))
                {
                    b.AddOp2(Opcode.SCopy, precompReg, targetReg);
                    return targetReg;
                }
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
                        if ((expr.TableName == null && !ctx.RowRequiresQualifier) ||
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
                    if (colInfo == null && CompileContext.IsRowidName(expr.Name) &&
                        ctx.TryResolveRowidCursor(expr.TableName, out int rowidCursor))
                    {
                        b.AddOp2(Opcode.Rowid, rowidCursor, targetReg);
                    }
                    else if (TryCompileColumnReadOverride(ctx, cursor, col, targetReg))
                    {
                    }
                    else if (colInfo?.IsGenerated == true && !colInfo.IsStored && colInfo.GeneratedExpr != null)
                    {
                        CompileVirtualGeneratedColumn(colInfo, targetReg, ctx);
                    }
                    else if (colInfo != null && QueryPlanningHelpers.IsIntegerPrimaryKey(colInfo))
                    {
                        b.AddOp2(Opcode.Rowid, cursor, targetReg);
                    }
                    else
                    {
                        EmitTableColumnRead(b, cursor, col, colInfo, targetReg);
                    }
                    break;
                }

            case ExprKind.Rowid:
                {
                    ctx.TryResolveRowidCursor(expr.TableName, out int cursor);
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
                    EmitValueAffinity(b, targetReg, expr.ComparisonAffinity);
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

                    int xReg = ctx.AllocTemp();
                    int loReg = ctx.AllocTemp();
                    int hiReg = ctx.AllocTemp();
                    int geReg = ctx.AllocTemp();
                    int leReg = ctx.AllocTemp();

                    Compile(x, xReg, ctx);
                    Compile(lo, loReg, ctx);
                    Compile(hi, hiReg, ctx);

                    EmitComparison(Opcode.Ge, xReg, loReg, geReg, ctx, ComparisonCollation(x, lo, ctx), ComparisonAffinity(x, lo, ctx));
                    EmitComparison(Opcode.Le, xReg, hiReg, leReg, ctx, ComparisonCollation(x, hi, ctx), ComparisonAffinity(x, hi, ctx));
                    b.AddOp3(Opcode.And, geReg, leReg, targetReg);
                    if (expr.Negated)
                        b.AddOp2(Opcode.Not, targetReg, targetReg);
                    break;
                }

            case ExprKind.In_List:
                {

                    int nVals = expr.Args!.Count - 1;
                    bool allConst = nVals >= 4 && !InListNeedsCollation(expr, ctx);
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
                        int hasNullReg = ctx.AllocTemp();
                        int valReg = ctx.AllocTemp();
                        int skipBuild = b.MakeLabel();
                        b.AddOp2(Opcode.NotNull, setReg, skipBuild);
                        b.AddOp2(Opcode.Integer, 0, hasNullReg);
                        for (int i = 1; i <= nVals; i++)
                        {
                            Compile(expr.Args[i], valReg, ctx);
                            int nonNullValue = b.MakeLabel();
                            int valueDone = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, valReg, nonNullValue);
                            b.AddOp2(Opcode.Integer, 1, hasNullReg);
                            b.AddOp2(Opcode.Goto, 0, valueDone);
                            b.ResolveLabel(nonNullValue);
                            EmitValueAffinity(b, valReg, InListAffinity(expr, ctx));
                            b.AddOp3(Opcode.EphAdd, setReg, 0, valReg);
                            b.ResolveLabel(valueDone);
                        }
                        b.AddOp2(Opcode.Integer, 1, setReg);
                        b.ResolveLabel(skipBuild);

                        int lhsReg = ctx.AllocTemp();
                        Compile(expr.Args[0], lhsReg, ctx);
                        EmitValueAffinity(b, lhsReg, InListAffinity(expr, ctx));
                        int nullLabel = b.MakeLabel();
                        int foundLabel = b.MakeLabel();
                        int noNullLabel = b.MakeLabel();
                        int endLabel = b.MakeLabel();
                        b.AddOp2(Opcode.IsNull, lhsReg, nullLabel);
                        b.AddOp3(Opcode.EphHas, setReg, foundLabel, lhsReg);
                        b.AddOp2(Opcode.IfNot, hasNullReg, noNullLabel);
                        b.AddOp2(Opcode.Null, 0, targetReg);
                        b.AddOp2(Opcode.Goto, 0, endLabel);
                        b.ResolveLabel(noNullLabel);
                        b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                        b.AddOp2(Opcode.Goto, 0, endLabel);
                        b.ResolveLabel(foundLabel);
                        b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                        b.AddOp2(Opcode.Goto, 0, endLabel);
                        b.ResolveLabel(nullLabel);
                        b.AddOp2(Opcode.Null, 0, targetReg);
                        b.ResolveLabel(endLabel);
                        break;
                    }

                    int lhsReg2 = ctx.AllocTemp();
                    Compile(expr.Args[0], lhsReg2, ctx);

                    int hasNullReg2 = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, hasNullReg2);
                    int nullLabel2 = b.MakeLabel();
                    int foundLabel2 = b.MakeLabel();
                    int noNullLabel2 = b.MakeLabel();
                    int endLabel2 = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, lhsReg2, nullLabel2);

                    for (int i = 1; i < expr.Args.Count; i++)
                    {
                        int valReg = ctx.AllocTemp();
                        Compile(expr.Args[i], valReg, ctx);
                        int nonNullValue = b.MakeLabel();
                        int valueDone = b.MakeLabel();
                        b.AddOp2(Opcode.NotNull, valReg, nonNullValue);
                        b.AddOp2(Opcode.Integer, 1, hasNullReg2);
                        b.AddOp2(Opcode.Goto, 0, valueDone);
                        b.ResolveLabel(nonNullValue);
                        EmitCompareJump(b, Opcode.Eq, lhsReg2, foundLabel2, valReg, InListCollation(expr, i, ctx), InListAffinity(expr, ctx));
                        b.ResolveLabel(valueDone);
                    }

                    b.AddOp2(Opcode.IfNot, hasNullReg2, noNullLabel2);
                    b.AddOp2(Opcode.Null, 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel2);
                    b.ResolveLabel(noNullLabel2);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel2);
                    b.ResolveLabel(foundLabel2);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel2);
                    b.ResolveLabel(nullLabel2);
                    b.AddOp2(Opcode.Null, 0, targetReg);
                    b.ResolveLabel(endLabel2);
                    break;
                }

            case ExprKind.In_Select:
                {

                    int setReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, setReg);
                    Affinity inAffinity = InSelectAffinity(expr, ctx);
                    int inCollation = DistinctKeyEmission.CollationCode(InSelectCollation(expr, ctx));
                    EmitSubqueryEval(expr.SubSelect!, setReg, InSubqueryMode(inAffinity, inCollation), ctx);

                    int lhsReg = ctx.AllocTemp();
                    Compile(expr.Args![0], lhsReg, ctx);
                    EmitValueAffinity(b, lhsReg, inAffinity);

                    int oneReg = ctx.AllocTemp();
                    int twoReg = ctx.AllocTemp();
                    int stateReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 1, oneReg);
                    b.AddOp2(Opcode.Integer, 2, twoReg);

                    int lhsNullLabel = b.MakeLabel();
                    int foundLabel = b.MakeLabel();
                    int noNullLabel = b.MakeLabel();
                    int emptyLabel = b.MakeLabel();
                    int endLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, lhsReg, lhsNullLabel);
                    int hasAddr = b.AddOp3(Opcode.EphHas, setReg, foundLabel, lhsReg);
                    b.Vdbe.AOp[hasAddr].P5 = (ushort)inCollation;

                    b.AddOp3(Opcode.BitAnd, setReg, twoReg, stateReg);
                    b.AddOp2(Opcode.IfNot, stateReg, noNullLabel);
                    b.AddOp2(Opcode.Null, 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel);
                    b.ResolveLabel(noNullLabel);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel);
                    b.ResolveLabel(foundLabel);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 0 : 1, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel);

                    b.ResolveLabel(lhsNullLabel);
                    b.AddOp3(Opcode.BitAnd, setReg, oneReg, stateReg);
                    b.AddOp2(Opcode.IfNot, stateReg, emptyLabel);
                    b.AddOp2(Opcode.Null, 0, targetReg);
                    b.AddOp2(Opcode.Goto, 0, endLabel);
                    b.ResolveLabel(emptyLabel);
                    b.AddOp2(Opcode.Integer, expr.Negated ? 1 : 0, targetReg);
                    b.ResolveLabel(endLabel);
                    break;
                }

            case ExprKind.Like:
            case ExprKind.Glob:
            case ExprKind.Regexp:
                {
                    if (expr.Kind == ExprKind.Like &&
                        TryCompileLikePrefix(expr, targetReg, ctx))
                        break;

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
                    if (TryCompileFtsAuxiliaryFunction(expr, targetReg, ctx))
                        break;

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
                            int realSumR = ctx.AllocTemp();
                            b.AddOp2(Opcode.Null, 0, targetReg);
                            b.AddOp2(Opcode.IfNot, cntR, doneL);
                            b.AddOp2(Opcode.SCopy, sumR, realSumR);
                            b.AddOp1(Opcode.RealAffinity, realSumR);
                            b.AddOp3(Opcode.Divide, realSumR, cntR, targetReg);
                            b.ResolveLabel(doneL);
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
                    var innerSel = expr.SubSelect!;
                    bool inlinedScalar = TryCompileScalarLookupInline(innerSel, targetReg, ctx) ||
                                         TryCompileScalarSumInline(innerSel, targetReg, ctx) ||
                                         TryCompileScalarCountInline(innerSel, targetReg, ctx);
                    if (!inlinedScalar)
                    {
                        EmitSubqueryEval(innerSel, targetReg, 2, ctx);
                    }
                    break;
                }

            case ExprKind.Exists:
                {
                    var innerSel = expr.SubSelect!;
                    bool inlined = TryCompileExistsInline(innerSel, expr.Negated, targetReg, ctx);
                    if (!inlined)
                    {

                        EmitSubqueryEval(innerSel, targetReg, 3, ctx);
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

    private static bool TryCompileLikePrefix(Expr expr, int targetReg, CompileContext ctx)
    {
        if (expr.Args == null || expr.Args.Count != 2)
            return false;

        var lhs = expr.Args[0];
        var rhs = expr.Args[1];
        if (lhs.Kind != ExprKind.Column ||
            rhs.Kind != ExprKind.Lit_String ||
            !TryGetSimpleAsciiLikePrefix(rhs.StrVal ?? "", out var prefix))
        {
            return false;
        }

        var (cursor, column, colInfo) = ctx.ResolveColumnFull(lhs.TableName, lhs.Name ?? "");
        if (!IsTextLikeColumn(colInfo) || HasMissingFieldDefault(colInfo))
            return false;

        var b = ctx.Builder;
        if (ctx.ColumnReadOverrides != null &&
            ctx.ColumnReadOverrides.TryGetValue((cursor, column), out var mapped))
        {
            if (mapped.IsRowid)
                return false;

            cursor = mapped.Cursor;
            column = mapped.Column;
        }

        int likeAddr = b.AddOp4Str(Opcode.LikePrefixColumn, cursor, column, targetReg, prefix);
        b.Vdbe.AOp[likeAddr].P5 = (ushort)(expr.Negated ? 1 : 0);
        return true;
    }

    private static bool TryGetSimpleAsciiLikePrefix(string pattern, out string prefix)
    {
        prefix = "";
        if (pattern.Length == 0 || pattern[^1] != '%')
            return false;

        for (int i = 0; i < pattern.Length - 1; i++)
        {
            char c = pattern[i];
            if (c > 0x7f || c == '%' || c == '_')
                return false;
        }

        prefix = pattern[..^1];
        return prefix.Length > 0;
    }

    private static bool IsTextLikeColumn(ColumnInfo? colInfo)
    {
        if (colInfo == null)
            return false;

        string typeName = colInfo.TypeName ?? "";
        return typeName.Contains("TEXT", StringComparison.OrdinalIgnoreCase) ||
               typeName.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
               typeName.Contains("CLOB", StringComparison.OrdinalIgnoreCase);
    }

}
