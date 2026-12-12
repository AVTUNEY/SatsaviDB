using System.Numerics;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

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
        if (!SqlIdentifier.Equals(from.TableName, cte.Name))
            return false;

        if (!TryGetMaxColumn(sel.Columns[0].Expression, out var maxColumn))
            return false;

        string cteColumnName = cte.ColumnNames is { Count: > 0 }
            ? cte.ColumnNames[0]
            : maxColumn;
        if (!SqlIdentifier.Equals(maxColumn, cteColumnName))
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
        if (!SqlIdentifier.Equals(from.TableName, cte.Name))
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
            !SqlIdentifier.Equals(expr.Name, "SUM") ||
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
        if (!SqlIdentifier.Equals(sel.From[0].TableName, cte.Name))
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
            !SqlIdentifier.Equals(expr.Name, "MAX") ||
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
            !SqlIdentifier.Equals(recursive.From[0].TableName, cte.Name) ||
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
           SqlIdentifier.Equals(expr.Name, columnName);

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
        for (int ci = 0; ci < ctes.Count; ci++)
        {
            var cte = ctes[ci];
            int cteCur = cteCursorBase + ci;
            b.AllocCursor(cteCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCur, 0);
            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames, schema, ctes);
            bool isRecursive = cte.Body.Prior != null && HasSelfRef(cte.Body.From, cte.Name);
            string bodySql = SqlReading(cte.Body, processedCtes);
            processedCtes.Add(cte);
            b.AddOp4Str(Opcode.SubQueryEval, cteCur, 0, 0, isRecursive ? SqlReading(SelectAllFrom(cte.Name), processedCtes) : bodySql);
            ctx.CteDefs[cte.Name] = (cteCur, cteTi);
        }
        ctx.VisibleCtes = ctes;
    }

    private static Select SelectAllFrom(string tableName) => new()
    {
        Columns = new List<ResultColumn> { new() { IsStar = true } },
        From = new List<FromItem> { new() { TableName = tableName } },
    };

    private static bool CanScanRecursiveSeedDirectly(Select seed, CompileContext ctx, DatabaseSchema schema)
    {
        if (seed.Prior != null || seed.Distinct || seed.GroupBy != null || seed.Having != null ||
            seed.OrderBy != null || seed.Limit != null)
            return false;
        foreach (ResultColumn column in seed.Columns)
        {
            if (SqlCompilerUtilities.ContainsAggCall(column.Expression) || HasWindowFunc(column.Expression))
                return false;
        }

        foreach (FromItem item in seed.From)
        {
            if (item.TableName == null || item.JoinOn != null || ctx.CteDefs.ContainsKey(item.TableName) ||
                schema.FindTable(item.TableName, item.SchemaName ?? "main") is not { RootPage: > 0, IsView: false })
                return false;
        }

        return true;
    }

    private static void EmitRecursiveSeedQuery(
        CteDefinition cte,
        Select seed,
        Expr? rowLimit,
        int cteCursor,
        int rowCountReg,
        int distinctSetReg,
        int columnCount,
        CompileContext ctx,
        VdbeBuilder b)
    {
        string seedSql = StatementSerializer.SelectToSql(seed);
        if (distinctSetReg >= 0)
            seedSql = $"SELECT DISTINCT * FROM ({seedSql})";
        if (rowLimit != null)
            seedSql = $"SELECT * FROM ({seedSql}) LIMIT {StatementSerializer.ExprToSql(rowLimit)}";

        b.AddOp4Str(Opcode.SubQueryEval, cteCursor, 0, 0, WithEarlierCtes(seedSql, cte, ctx));
        b.AddOp2(Opcode.EphCount, cteCursor, rowCountReg);
        if (distinctSetReg < 0)
            return;

        int scanEnd = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cteCursor, scanEnd);
        int scanTop = b.Vdbe.NOp;
        int rowBase = ctx.AllocTemp(columnCount);
        for (int i = 0; i < columnCount; i++)
            b.AddOp3(Opcode.Column, cteCursor, i, rowBase + i);
        int known = b.MakeLabel();
        EmitSkipKnownRow(distinctSetReg, rowBase, columnCount, known, ctx, b);
        b.ResolveLabel(known);
        b.AddOp2(Opcode.Next, cteCursor, scanTop);
        b.ResolveLabel(scanEnd);
    }

    private static List<CteDefinition> EarlierCtes(CteDefinition cte, CompileContext ctx)
    {
        var earlier = new List<CteDefinition>();
        foreach (CteDefinition definition in ctx.VisibleCtes ?? [])
        {
            if (ReferenceEquals(definition, cte))
                break;
            earlier.Add(definition);
        }

        return ExprCompiler.MergeVisibleCtes(earlier, cte.Body.Ctes) ?? earlier;
    }

    private static string WithEarlierCtes(string sql, CteDefinition cte, CompileContext ctx)
    {
        List<CteDefinition> earlier = EarlierCtes(cte, ctx);
        return earlier.Count == 0
            ? sql
            : "WITH " + string.Join(", ", earlier.ConvertAll(StatementSerializer.CteToSql)) + " " + WithoutLeadingWith(sql);
    }

    private static string WithoutLeadingWith(string sql)
        => sql.StartsWith("WITH ", StringComparison.Ordinal) ? $"SELECT * FROM ({sql})" : sql;

    private static TableInfo EmitOpenRecursiveTermSource(
        FromItem item, CteDefinition cte, int cursor, CompileContext ctx, DatabaseSchema schema, VdbeBuilder b)
    {
        bool isCte = item.TableName != null && item.SchemaName == null && ctx.CteDefs.ContainsKey(item.TableName);
        if (!isCte && item.TableName != null && item.FuncName == null &&
            schema.FindTable(item.TableName, item.SchemaName ?? "main") is { RootPage: > 0, IsView: false } table)
        {
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, table.RootPage, table);
            return table;
        }

        var source = item.ShallowCopy();
        source.Join = JoinType.None;
        source.JoinOn = null;
        var select = new Select
        {
            Columns = new List<ResultColumn> { new() { IsStar = true } },
            From = new List<FromItem> { source },
        };
        var columns = MetadataCompiler.MakeSubSelectTableInfo(
            item.Alias ?? item.TableName ?? item.FuncName ?? "", select, null, schema, ctx.VisibleCtes);
        int opened = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, opened);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);
        b.AddOp4Str(Opcode.SubQueryEval, cursor, 0, 0,
            WithEarlierCtes(StatementSerializer.SelectToSql(select), cte, ctx));
        b.ResolveLabel(opened);
        return columns;
    }

    private readonly record struct RecursiveJoinLoop(
        int Cursor, int TopAddress, int NextLabel, int EndLabel, int BodyLabel, int MatchedReg, int NullRowReg);

    private static void EmitRecursiveJoinCondition(Expr? condition, int skipLabel, CompileContext ctx, VdbeBuilder b)
    {
        if (condition == null)
            return;
        int conditionReg = ctx.AllocTemp();
        ExprCompiler.Compile(condition, conditionReg, ctx);
        b.AddOp2(Opcode.IfNot, conditionReg, skipLabel);
    }

    private static RecursiveJoinLoop EmitRecursiveJoinStart(
        FromItem item, int cursor, CompileContext ctx, VdbeBuilder b)
    {
        int matchedReg = -1;
        int nullRowReg = -1;
        if ((item.Join & JoinType.Left) != 0)
        {
            matchedReg = ctx.AllocTemp();
            nullRowReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, matchedReg);
            b.AddOp2(Opcode.Integer, 0, nullRowReg);
        }

        int next = b.MakeLabel();
        int end = b.MakeLabel();
        int body = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, end);
        int top = b.Vdbe.NOp;
        EmitRecursiveJoinCondition(item.JoinOn, next, ctx, b);
        if (matchedReg >= 0)
            b.AddOp2(Opcode.Integer, 1, matchedReg);
        b.ResolveLabel(body);
        return new RecursiveJoinLoop(cursor, top, next, end, body, matchedReg, nullRowReg);
    }

    private static void EmitRecursiveJoinEnd(RecursiveJoinLoop loop, VdbeBuilder b)
    {
        int done = b.MakeLabel();
        b.ResolveLabel(loop.NextLabel);
        if (loop.MatchedReg >= 0)
            b.AddOp2(Opcode.If, loop.NullRowReg, done);
        b.AddOp2(Opcode.Next, loop.Cursor, loop.TopAddress);
        b.ResolveLabel(loop.EndLabel);
        if (loop.MatchedReg >= 0)
        {
            b.AddOp2(Opcode.If, loop.MatchedReg, done);
            b.AddOp2(Opcode.Integer, 1, loop.NullRowReg);
            b.AddOp2(Opcode.NullRow, loop.Cursor, 0);
            b.AddOp2(Opcode.Goto, 0, loop.BodyLabel);
        }

        b.ResolveLabel(done);
    }

    private static void EmitSkipKnownRow(
        int distinctSetReg, int rowBase, int columnCount, int skipLabel, CompileContext ctx, VdbeBuilder b)
    {
        if (distinctSetReg < 0)
            return;
        int keyReg = ctx.AllocTemp();
        DistinctKeyEmission.EmitKeyRecord(b, rowBase, columnCount, keyReg, null);
        b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, keyReg);
        b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, keyReg);
    }

    private static void CompileRecursiveCte(
        CteDefinition cte,
        long? rowsRead,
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

        var cteTi = new TableInfo { Name = cte.Name, Schema = "main", IsTransient = true };
        var seedCtx = new CompileContext { Builder = b, Schema = schema, VisibleCtes = EarlierCtes(cte, ctx) };
        bool scansSeedDirectly = CanScanRecursiveSeedDirectly(seedSel, ctx, schema);

        var seedOpens = new List<(int cursor, int rootPage, TableInfo table)>();
        foreach (var fi in seedSel.From)
        {
            if (!scansSeedDirectly || fi.TableName == null) continue;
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

        var seedCols = scansSeedDirectly ? ExpandResultColumns(seedSel.Columns, seedCtx) : new List<ResultColumn>();
        if (!scansSeedDirectly)
        {
            cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, seedSel, cte.ColumnNames, schema, ctx.VisibleCtes);
            nCteCols = cteTi.Columns.Count;
        }

        if (nCteCols == 0) nCteCols = seedCols.Count;
        for (int i = cteTi.Columns.Count; i < nCteCols; i++)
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
        int rowWidth = Math.Max(nCteCols, 1);
        int distinctSetReg = -1;
        if (recSel.CompoundOp == CompoundOp.Union)
        {
            distinctSetReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Null, 0, distinctSetReg);
        }

        int rowLimitReg = -1;
        Expr? rowLimit = recSel.Limit;
        if (recSel.Limit is { Kind: ExprKind.Lit_Int, IntVal: >= 0 } ownLimit)
            rowsRead = Math.Min(rowsRead ?? long.MaxValue, ownLimit.IntVal);
        if (rowsRead is { } readableRows && (rowLimit is null or { Kind: ExprKind.Lit_Int, IntVal: >= 0 }))
            rowLimit = new Expr { Kind = ExprKind.Lit_Int, IntVal = readableRows };
        if (rowLimit is { Kind: ExprKind.Lit_Int, IntVal: >= 0 })
        {
            rowLimitReg = ctx.AllocTemp();
            EmitRecursiveCounterInteger(b, rowLimitReg, rowLimit.IntVal);
        }
        int loopEnd = b.MakeLabel();
        if (!scansSeedDirectly)
            EmitRecursiveSeedQuery(cte, seedSel, rowLimit, cteCursor, cteRowidReg, distinctSetReg, rowWidth, ctx, b);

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
        if (!scansSeedDirectly)
            b.AddOp2(Opcode.Goto, 0, seedSkipL);
        else if (seedSel.Where != null)
        {
            int wcReg = seedCtx.AllocTemp();
            ExprCompiler.Compile(seedSel.Where, wcReg, seedCtx);
            b.AddOp2(Opcode.IfNot, wcReg, seedSkipL);
        }

        int seedBase = seedCtx.AllocTemp(Math.Max(nCteCols, 1));
        for (int i = 0; i < seedCols.Count && i < nCteCols; i++)
            ExprCompiler.Compile(seedCols[i].Expression!, seedBase + i, seedCtx);

        EmitSkipKnownRow(distinctSetReg, seedBase, rowWidth, seedSkipL, seedCtx, b);
        int seedRecReg = seedCtx.AllocTemp();
        if (rowLimitReg >= 0)
            ExprCompiler.EmitRowidStop(b, Opcode.Ge, cteRowidReg, seedSkipL, rowLimitReg);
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

        var recCtx = new CompileContext(ctx) { VisibleCtes = EarlierCtes(cte, ctx) };

        recCtx.Tables = new List<(string?, TableInfo, int)>(ctx.Tables);
        bool replaced = false;
        for (int i = 0; i < recCtx.Tables.Count; i++)
        {
            var (a, ti, _) = recCtx.Tables[i];
            if (SqlIdentifier.Equals(a, cte.Name)
                || SqlIdentifier.Equals(ti.Name, cte.Name))
            { recCtx.Tables[i] = (a, cteTi, cteCursor); replaced = true; break; }
        }
        if (!replaced)
            recCtx.Tables.Add((cte.Name, cteTi, cteCursor));

        int recSkipL = b.MakeLabel();
        var recursiveJoins = new List<RecursiveJoinLoop>();
        foreach (FromItem item in recSel.From)
        {
            if (SqlIdentifier.Equals(item.TableName, cte.Name) || SqlIdentifier.Equals(item.Alias, cte.Name))
            {
                string? cteAlias = item.Alias ?? item.TableName;
                if (!recCtx.Tables.Exists(known => SqlIdentifier.Equals(known.Item1, cteAlias)))
                    recCtx.Tables.Add((cteAlias, cteTi, cteCursor));
                EmitRecursiveJoinCondition(item.JoinOn, CurrentSkipLabel(), recCtx, b);
                continue;
            }

            if ((item.Join & (JoinType.Right | JoinType.Full)) != 0)
                throw new SatsaviException("RIGHT and FULL JOIN are not supported in the recursive part of a query");
            int sourceCursor = cursorCount++;
            b.AllocCursor(sourceCursor + 1);
            TableInfo sourceTable = EmitOpenRecursiveTermSource(item, cte, sourceCursor, ctx, schema, b);
            recCtx.Tables.Add((item.Alias ?? item.TableName, sourceTable, sourceCursor));
            recursiveJoins.Add(EmitRecursiveJoinStart(item, sourceCursor, recCtx, b));
        }

        int CurrentSkipLabel() => recursiveJoins.Count == 0 ? recSkipL : recursiveJoins[^1].NextLabel;

        int rowSkipL = CurrentSkipLabel();
        if (recSel.Where != null)
        {
            int wReg = recCtx.AllocTemp();
            ExprCompiler.Compile(recSel.Where, wReg, recCtx);
            b.AddOp2(Opcode.IfNot, wReg, rowSkipL);
        }

        var recCols = ExpandResultColumns(recSel.Columns, recCtx);
        int recBase = recCtx.AllocTemp(Math.Max(nCteCols, 1));
        for (int i = 0; i < recCols.Count && i < nCteCols; i++)
            ExprCompiler.Compile(recCols[i].Expression!, recBase + i, recCtx);

        EmitSkipKnownRow(distinctSetReg, recBase, rowWidth, rowSkipL, recCtx, b);
        int recRecReg = recCtx.AllocTemp();
        if (rowLimitReg >= 0)
            ExprCompiler.EmitRowidStop(b, Opcode.Ge, cteRowidReg, loopEnd, rowLimitReg);
        b.AddOp2(Opcode.AddImm, cteRowidReg, 1);
        b.AddOp3(Opcode.MakeRecord, recBase, Math.Max(nCteCols, 1), recRecReg);
        b.AddOp3(Opcode.Insert, cteCursor, recRecReg, cteRowidReg);

        for (int i = recursiveJoins.Count - 1; i >= 0; i--)
            EmitRecursiveJoinEnd(recursiveJoins[i], b);

        b.ResolveLabel(recSkipL);
        b.AddOp2(Opcode.Next, cteCursor, innerTop);
        b.ResolveLabel(innerEnd);

        b.AddOp2(Opcode.SCopy, frontierEndReg, scanStartReg);
        b.AddOp2(Opcode.SCopy, cteRowidReg, frontierEndReg);
        b.AddOp2(Opcode.Goto, 0, loopTopPc);
        b.ResolveLabel(loopEnd);

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, ti, oldCursor) = ctx.Tables[i];
            if (SqlIdentifier.Equals(ti.Name, cte.Name)
                || SqlIdentifier.Equals(alias, cte.Name))
            {
                ctx.Tables[i] = (alias, cteTi, cteCursor);
                for (int j = 0; j < cursorMap.Count; j++)
                    if (cursorMap[j].cursor == oldCursor)
                    { cursorMap[j] = (cteCursor, cursorMap[j].endLabel); break; }
            }
        }
    }

}
