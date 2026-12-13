using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class RecursionRows
    {
        public required int Cursor { get; init; }
        public required int RowCountReg { get; init; }
        public required int DistinctSetReg { get; init; }
        public required TableInfo Table { get; init; }
        public required CompoundOrdering? Ordering { get; init; }

        public int Width => Math.Max(Table.Columns.Count, 1);

        private int KeyCount => Ordering?.KeyCount ?? 0;

        public int AllocateRow(CompileContext ctx) => ctx.AllocTemp(Width + KeyCount);

        public void EmitAdd(int rowBase, int skipLabel, CompileContext ctx, VdbeBuilder b)
        {
            EmitSkipKnownRow(DistinctSetReg, rowBase, Width, skipLabel, ctx, b);
            Ordering?.EmitKeys(b, rowBase + Width, rowBase);
            int recordReg = ctx.AllocTemp();
            b.AddOp2(Opcode.AddImm, RowCountReg, 1);
            b.AddOp3(Opcode.MakeRecord, rowBase, Width + KeyCount, recordReg);
            b.AddOp3(Opcode.Insert, Cursor, recordReg, RowCountReg);
        }

        public void EmitTakeNext(int emptyLabel, VdbeBuilder b)
            => b.AddOp4(Opcode.EphTakeNext, Cursor, emptyLabel, Width,
                new P4Union { Ai = Ordering!.Descending, P = Ordering.Collations }, P4Type.IntArray);
    }

    private sealed class RecursionReader
    {
        public required Select Reader { get; init; }
        public required List<ResultColumn> Results { get; init; }
        public required CompileContext Context { get; init; }
        public required int RecursionLimitReg { get; init; }
        public required int RecursionOffsetReg { get; init; }
        public required int LimitReg { get; init; }
        public required int OffsetReg { get; init; }

        public void EmitRow(int endLabel, VdbeBuilder b)
        {
            int rowHandled = b.MakeLabel();
            int rowHidden = b.MakeLabel();
            if (RecursionOffsetReg >= 0)
                b.AddOp3(Opcode.IfPos, RecursionOffsetReg, rowHidden, 1);
            EmitRecursiveJoinCondition(Reader.Where, rowHandled, Context, b);
            if (OffsetReg >= 0)
                b.AddOp3(Opcode.IfPos, OffsetReg, rowHandled, 1);

            int resultBase = Context.AllocTemp(Results.Count);
            for (int i = 0; i < Results.Count; i++)
                ExprCompiler.Compile(Results[i].Expression!, resultBase + i, Context);
            b.AddOp2(Opcode.ResultRow, resultBase, Results.Count);
            if (LimitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, LimitReg, endLabel);

            b.ResolveLabel(rowHandled);
            if (RecursionLimitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, RecursionLimitReg, endLabel);
            b.ResolveLabel(rowHidden);
        }
    }

    private static bool IsRecursive(CteDefinition cte)
        => cte.Body.CompoundOp is CompoundOp.UnionAll or CompoundOp.Union &&
           cte.Body.Prior != null && ReadsTable(cte.Body.From, cte.Name);

    private static bool LimitsOrOrdersRecursion(CteDefinition cte)
        => cte.Body.Limit != null || cte.Body.Offset != null || cte.Body.OrderBy is { Count: > 0 };

    internal static bool ReadsRecursion(Select select)
    {
        for (Select? branch = select; branch != null; branch = branch.Prior)
        {
            if (branch.Ctes?.Exists(cte => IsRecursive(cte) || ReadsRecursion(cte.Body)) == true ||
                branch.From.Exists(item => item.SubSelect != null && ReadsRecursion(item.SubSelect)))
                return true;
        }

        return false;
    }

    private static bool ReadsEveryRow(Select select)
        => select.GroupBy is { Count: > 0 } || select.Having != null || select.OrderBy is { Count: > 0 } ||
           select.WindowDefs != null || select.Columns.Exists(
               column => SqlCompilerUtilities.ContainsAggCall(column.Expression) || HasWindowFunc(column.Expression));

    private static int SubqueryMode(Select reader, Select source)
        => !ReadsEveryRow(reader) && ReadsRecursion(source) ? VdbeExecutor.SubqueryRowsOnDemand : 0;

    private static bool TryCompileRecursionReader(
        Select reader, VdbeBuilder b, DatabaseSchema schema, CompileContext ctx, int initAddr)
    {
        if (reader.Ctes == null || reader.Distinct || reader.From.Count != 1 || ReadsEveryRow(reader) ||
            reader.Ctes.Find(cte => SqlIdentifier.Equals(cte.Name, reader.From[0].TableName)) is not { } recursion ||
            !IsRecursive(recursion))
            return false;

        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, CompilerMarker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
        ctx.VisibleCtes = ExprCompiler.MergeVisibleCtes(ctx.VisibleCtes, reader.Ctes);
        int cursorCount = 0;
        List<ResultColumn> results = CompileRecursion(recursion, reader, b, schema, ctx, ref cursorCount).Results!;
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(results.Count);
        for (int i = 0; i < results.Count; i++)
            b.SetColName(i, 0, StatementSerializer.ResultName(results[i]));
        return true;
    }

    private static RecursionReader CreateRecursionReader(
        CteDefinition cte, Select reader, RecursionRows rows, int endLabel, CompileContext ctx, VdbeBuilder b)
    {
        var rowContext = new CompileContext(ctx)
        {
            Tables = [(reader.From[0].Alias ?? cte.Name, rows.Table, rows.Cursor)],
        };
        return new RecursionReader
        {
            Reader = reader,
            Results = ExpandResultColumns(reader.Columns, rowContext),
            Context = rowContext,
            RecursionLimitReg = EmitRowLimit(cte.Body.Limit, endLabel, ctx, b),
            RecursionOffsetReg = EmitRowOffset(cte.Body.Offset, ctx, b),
            LimitReg = EmitRowLimit(reader.Limit, endLabel, ctx, b),
            OffsetReg = EmitRowOffset(reader.Offset, ctx, b),
        };
    }

    private static int EmitRowLimit(Expr? limit, int endLabel, CompileContext ctx, VdbeBuilder b)
    {
        if (limit == null)
            return -1;
        int limitReg = ctx.AllocTemp();
        ExprCompiler.CompileRowCount(limit, limitReg, ctx);
        b.AddOp2(Opcode.IfNot, limitReg, endLabel);
        return limitReg;
    }

    private static int EmitRowOffset(Expr? offset, CompileContext ctx, VdbeBuilder b)
    {
        if (offset == null)
            return -1;
        int offsetReg = ctx.AllocTemp();
        ExprCompiler.CompileOffset(offset, offsetReg, ctx);
        return offsetReg;
    }

    private static (RecursionRows Rows, List<ResultColumn>? Results) CompileRecursion(
        CteDefinition cte, Select? reader, VdbeBuilder b, DatabaseSchema schema, CompileContext ctx, ref int cursorCount)
    {
        (Select seed, List<Select> terms) = SplitRecursion(cte);
        int cursor = AllocateCursor(b, ref cursorCount);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);

        TableInfo table = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, seed, cte.ColumnNames, schema, ctx.VisibleCtes);
        table.IsTransient = true;
        ctx.CteDefs[cte.Name] = (cursor, table);
        var rows = new RecursionRows
        {
            Cursor = cursor,
            RowCountReg = ctx.AllocTemp(),
            DistinctSetReg = cte.Body.CompoundOp == CompoundOp.Union ? ctx.AllocTemp() : -1,
            Table = table,
            Ordering = cte.Body.OrderBy is { Count: > 0 } ? RecursionOrdering(cte, seed, ctx, schema) : null,
        };
        b.AddOp2(Opcode.Integer, 0, rows.RowCountReg);
        if (rows.DistinctSetReg >= 0)
            b.AddOp2(Opcode.Null, 0, rows.DistinctSetReg);

        int endLabel = b.MakeLabel();
        RecursionReader? output = reader == null ? null : CreateRecursionReader(cte, reader, rows, endLabel, ctx, b);
        EmitRecursionSeed(cte, seed, rows, b, schema, ctx, ref cursorCount);
        if (rows.Ordering != null)
            EmitOrderedRecursion(cte, terms, rows, output, endLabel, b, schema, ctx, ref cursorCount);
        else
            EmitRecursionInSteps(cte, terms, rows, output, endLabel, b, schema, ctx, ref cursorCount);
        b.ResolveLabel(endLabel);
        cursorCount = Math.Max(cursorCount, b.Vdbe.NCursor);
        return (rows, output?.Results);
    }

    private static int AllocateCursor(VdbeBuilder b, ref int cursorCount)
    {
        int cursor = Math.Max(cursorCount, b.Vdbe.NCursor);
        cursorCount = cursor + 1;
        b.AllocCursor(cursorCount);
        return cursor;
    }

    private static (Select Seed, List<Select> Terms) SplitRecursion(CteDefinition cte)
    {
        var terms = new List<Select>();
        Select? part = cte.Body;
        for (; part != null && ReadsTable(part.From, cte.Name); part = part.Prior)
            terms.Add(part);
        terms.Reverse();
        return part == null ? throw new SatsaviException($"circular reference: {cte.Name}") : (part, terms);
    }

    private static CompoundOrdering RecursionOrdering(
        CteDefinition cte, Select seed, CompileContext ctx, DatabaseSchema schema)
    {
        var branches = new List<(Select Sel, CompoundOp Op)>();
        for (Select? part = cte.Body; part != null; part = part.Prior)
            branches.Add((part, part.CompoundOp));
        branches.Reverse();
        TableInfo unnamed = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, seed, null, schema, ctx.VisibleCtes);
        return CompoundOrdering.Create(cte.Body, branches, unnamed.Columns.ConvertAll(column => column.Name), schema);
    }

    private static void EmitRecursionSeed(
        CteDefinition cte, Select seed, RecursionRows rows, VdbeBuilder b, DatabaseSchema schema, CompileContext ctx,
        ref int cursorCount)
    {
        if (CanScanRecursiveSeedDirectly(seed, ctx, schema))
        {
            EmitScannedSeed(cte, seed, rows, b, schema, ctx, ref cursorCount);
            return;
        }

        string seedSql = WithEarlierCtes(StatementSerializer.SelectToSql(seed), cte, ctx);
        if (rows.DistinctSetReg < 0 && rows.Ordering == null)
        {
            b.AddOp4Str(Opcode.SubQueryEval, rows.Cursor, 0, 0, seedSql);
            b.AddOp2(Opcode.EphCount, rows.Cursor, rows.RowCountReg);
            return;
        }

        int seedCursor = AllocateCursor(b, ref cursorCount);
        b.AddOp2(Opcode.OpenEphemeral, seedCursor, 0);
        b.AddOp4Str(Opcode.SubQueryEval, seedCursor, 0, 0, seedSql);
        int scanEnd = b.MakeLabel();
        int known = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, seedCursor, scanEnd);
        int scanTop = b.Vdbe.NOp;
        int rowBase = rows.AllocateRow(ctx);
        for (int i = 0; i < rows.Width; i++)
            b.AddOp3(Opcode.Column, seedCursor, i, rowBase + i);
        rows.EmitAdd(rowBase, known, ctx, b);
        b.ResolveLabel(known);
        b.AddOp2(Opcode.Next, seedCursor, scanTop);
        b.ResolveLabel(scanEnd);
    }

    private static void EmitScannedSeed(
        CteDefinition cte, Select seed, RecursionRows rows, VdbeBuilder b, DatabaseSchema schema, CompileContext ctx,
        ref int cursorCount)
    {
        var seedContext = new CompileContext { Builder = b, Schema = schema, VisibleCtes = EarlierCtes(cte, ctx) };
        var scans = new List<(int Cursor, int Top, int End)>();
        foreach (FromItem item in seed.From)
        {
            TableInfo table = schema.FindTable(item.TableName!, item.SchemaName ?? "main")!;
            int cursor = AllocateCursor(b, ref cursorCount);
            seedContext.Tables.Add((item.Alias ?? item.TableName, table, cursor));
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, table.RootPage, table);
        }

        foreach ((_, _, int cursor) in seedContext.Tables)
        {
            int end = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursor, end);
            scans.Add((cursor, b.Vdbe.NOp, end));
        }

        int skip = b.MakeLabel();
        EmitRecursiveJoinCondition(seed.Where, skip, seedContext, b);
        EmitRecursionRow(ExpandResultColumns(seed.Columns, seedContext), rows, skip, seedContext, b);
        b.ResolveLabel(skip);
        for (int i = scans.Count - 1; i >= 0; i--)
        {
            b.AddOp2(Opcode.Next, scans[i].Cursor, scans[i].Top);
            b.ResolveLabel(scans[i].End);
        }
    }

    private static void EmitRecursionRow(
        List<ResultColumn> columns, RecursionRows rows, int skipLabel, CompileContext ctx, VdbeBuilder b)
    {
        int rowBase = rows.AllocateRow(ctx);
        for (int i = 0; i < columns.Count && i < rows.Width; i++)
            ExprCompiler.Compile(columns[i].Expression!, rowBase + i, ctx);
        rows.EmitAdd(rowBase, skipLabel, ctx, b);
    }

    private static void EmitOrderedRecursion(
        CteDefinition cte, List<Select> terms, RecursionRows rows, RecursionReader? output, int endLabel,
        VdbeBuilder b, DatabaseSchema schema, CompileContext ctx, ref int cursorCount)
    {
        int top = b.Vdbe.NOp;
        rows.EmitTakeNext(endLabel, b);
        output?.EmitRow(endLabel, b);
        foreach (Select term in terms)
            EmitRecursiveTerm(cte, term, rows, b, schema, ctx, ref cursorCount);
        b.AddOp2(Opcode.Goto, 0, top);
    }

    private static void EmitRecursionInSteps(
        CteDefinition cte, List<Select> terms, RecursionRows rows, RecursionReader? output, int endLabel,
        VdbeBuilder b, DatabaseSchema schema, CompileContext ctx, ref int cursorCount)
    {
        int stepStartReg = ctx.AllocTemp();
        int stepEndReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, stepStartReg);
        b.AddOp2(Opcode.SCopy, rows.RowCountReg, stepEndReg);

        int stepTop = b.Vdbe.NOp;
        b.AddOp3(Opcode.Ge, stepStartReg, endLabel, stepEndReg);
        int stepDone = b.MakeLabel();
        int seek = b.AddOp3(Opcode.EphSeekFrom, rows.Cursor, stepStartReg, stepDone);
        b.Vdbe.AOp[seek].P5 = (ushort)stepEndReg;
        int rowTop = b.Vdbe.NOp;
        output?.EmitRow(endLabel, b);
        foreach (Select term in terms)
            EmitRecursiveTerm(cte, term, rows, b, schema, ctx, ref cursorCount);
        b.AddOp2(Opcode.Next, rows.Cursor, rowTop);
        b.ResolveLabel(stepDone);

        b.AddOp2(Opcode.SCopy, stepEndReg, stepStartReg);
        b.AddOp2(Opcode.SCopy, rows.RowCountReg, stepEndReg);
        b.AddOp2(Opcode.Goto, 0, stepTop);
    }

    private static void EmitRecursiveTerm(
        CteDefinition cte, Select term, RecursionRows rows, VdbeBuilder b, DatabaseSchema schema, CompileContext ctx,
        ref int cursorCount)
    {
        var termContext = new CompileContext(ctx)
        {
            VisibleCtes = EarlierCtes(cte, ctx),
            Tables = new List<(string?, TableInfo, int)>(),
        };
        int termDone = b.MakeLabel();
        var joins = new List<RecursiveJoinLoop>();
        int CurrentSkipLabel() => joins.Count == 0 ? termDone : joins[^1].NextLabel;
        foreach (FromItem item in term.From)
        {
            if (SqlIdentifier.Equals(item.TableName, cte.Name))
            {
                termContext.Tables.Add((item.Alias ?? item.TableName, rows.Table, rows.Cursor));
                EmitRecursiveJoinCondition(item.JoinOn, CurrentSkipLabel(), termContext, b);
                continue;
            }

            if ((item.Join & (JoinType.Right | JoinType.Full)) != 0)
                throw new SatsaviException("RIGHT and FULL JOIN are not supported in the recursive part of a query");
            int cursor = AllocateCursor(b, ref cursorCount);
            TableInfo table = EmitOpenRecursiveTermSource(item, cte, cursor, ctx, schema, b);
            termContext.Tables.Add((item.Alias ?? item.TableName, table, cursor));
            joins.Add(EmitRecursiveJoinStart(item, cursor, termContext, b));
        }

        int skip = CurrentSkipLabel();
        EmitRecursiveJoinCondition(term.Where, skip, termContext, b);
        EmitRecursionRow(ExpandResultColumns(term.Columns, termContext), rows, skip, termContext, b);
        for (int i = joins.Count - 1; i >= 0; i--)
            EmitRecursiveJoinEnd(joins[i], b);
        b.ResolveLabel(termDone);
    }
}
