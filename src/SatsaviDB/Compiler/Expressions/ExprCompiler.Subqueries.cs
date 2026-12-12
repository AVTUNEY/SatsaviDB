using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    private const ushort NotExistsExistsOnly = 0x01;

    private static void EmitSubqueryEval(Select subquery, int targetReg, int mode, CompileContext ctx)
    {
        var b = ctx.Builder;
        var ownCtes = subquery.Ctes;
        subquery.Ctes = MergeVisibleCtes(ctx.VisibleCtes, ownCtes);
        string sql;
        List<Expr> arguments;
        try
        {
            sql = CorrelatedSubqueryBinder.Serialize(subquery, ctx, out arguments);
        }
        finally
        {
            subquery.Ctes = ownCtes;
        }

        int argBase = 0;
        if (arguments.Count > 0)
        {
            argBase = ctx.AllocTemp(arguments.Count);
            for (int i = 0; i < arguments.Count; i++)
                Compile(arguments[i], argBase + i, ctx);
        }

        int addr = b.AddOp4Str(Opcode.SubQueryEval, targetReg, mode, argBase, sql);
        b.Vdbe.AOp[addr].P5 = (ushort)arguments.Count;
    }

    internal static List<CteDefinition>? MergeVisibleCtes(List<CteDefinition>? visible, List<CteDefinition>? own)
    {
        if (visible is not { Count: > 0 })
            return own;

        var merged = new List<CteDefinition>(visible.Count + (own?.Count ?? 0));
        foreach (var cte in visible)
        {
            bool shadowed = false;
            if (own != null)
                foreach (var inner in own)
                    shadowed |= SqlIdentifier.Equals(inner.Name, cte.Name);
            if (!shadowed)
                merged.Add(cte);
        }
        if (own != null)
            merged.AddRange(own);
        return merged;
    }

    private static bool TryCompileScalarLookupInline(Select innerSel, int targetReg, CompileContext ctx)
    {
        if (innerSel.Prior != null || innerSel.From.Count != 1 || innerSel.Columns.Count != 1)
            return false;
        var resultExpression = innerSel.Columns[0].Expression;
        if (resultExpression == null)
            return false;
        if (innerSel.Where == null || !ReturnsMatchingRowsUnchanged(innerSel))
            return false;

        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null)
            return false;
        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0 || innerTable.WithoutRowid)
            return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree)
            return false;

        var innerAlias = fromItem.Alias ?? fromItem.TableName;
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(innerSel.Where, conjuncts);
        foreach (var conjunct in conjuncts)
        {
            if (!TryExtractInnerEqOuter(conjunct, innerAlias, innerTable, ctx,
                    out var innerColumn, out var outerExpression) ||
                outerExpression == null ||
                innerColumn < 0 || innerColumn >= innerTable.Columns.Count ||
                !QueryPlanningHelpers.IsIntegerPrimaryKey(innerTable.Columns[innerColumn]))
            {
                continue;
            }

            var b = ctx.Builder;
            var innerCursor = b.NextCursorSlot;
            b.AllocCursor(innerCursor + 1);
            var openDone = b.MakeLabel();
            b.AddOp2(Opcode.Once, b.Vdbe.NOp, openDone);
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
            b.ResolveLabel(openDone);

            var keyRegister = ctx.AllocTemp();
            CompileProbeKey(outerExpression, keyRegister, ctx, innerTable.Columns[innerColumn]);
            b.AddOp2(Opcode.Null, 0, targetReg);
            var notFound = b.MakeLabel();
            b.AddOp2(Opcode.MustBeInt, keyRegister, notFound);
            b.AddOp3(Opcode.NotExists, innerCursor, notFound, keyRegister);

            ctx.PushInlineScope((innerAlias, innerTable, innerCursor));
            EmitResidualWhereCheck(conjuncts, conjunct, notFound, ctx);
            Compile(resultExpression, targetReg, ctx);
            ctx.PopInlineScope();
            b.ResolveLabel(notFound);
            return true;
        }

        return false;
    }

    private static bool ReturnsMatchingRowsUnchanged(Select select)
    {
        if (select.GroupBy != null || select.Having != null || !KeepsFirstRow(select))
            return false;
        foreach (ResultColumn column in select.Columns)
        {
            if (SqlCompilerUtilities.ContainsAggCall(column.Expression) || ContainsWindowFunction(column.Expression))
                return false;
        }

        return true;
    }

    private static bool KeepsFirstRow(Select select)
        => select.Limit is null or { Kind: ExprKind.Lit_Int, IntVal: not 0 } &&
           select.Offset is null or { Kind: ExprKind.Lit_Int, IntVal: <= 0 };

    private static bool ContainsWindowFunction(Expr? expr)
        => expr != null &&
           (expr.Over != null || ContainsWindowFunction(expr.LeftExpr) || expr.Args?.Exists(ContainsWindowFunction) == true);

    private static bool TryCompileScalarSumInline(Select innerSel, int targetReg, CompileContext ctx)
    {
        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;
        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;
        if (innerSel.GroupBy != null || innerSel.Having != null || innerSel.Limit != null) return false;
        if (innerSel.Columns.Count != 1 || innerSel.Where == null) return false;

        var resultExpr = innerSel.Columns[0].Expression;
        if (resultExpr?.Kind != ExprKind.Function) return false;
        if (!SqlIdentifier.Equals(resultExpr.Name, "SUM")) return false;
        if (resultExpr.Args == null || resultExpr.Args.Count != 1) return false;

        string innerAlias = fromItem.Alias ?? fromItem.TableName;
        if (!TryAsInnerCol(resultExpr.Args[0], innerAlias, innerTable, out _))
            return false;

        var conjuncts = new List<Expr>();
        CollectAndConjuncts(innerSel.Where, conjuncts);
        if (conjuncts.Count != 1)
            return false;

        var conj = conjuncts[0];
        if (!TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr))
            return false;

        IndexInfo? matchIdx = null;
        foreach (var idx in ctx.Schema.IndexesForTable(innerTable))
        {
            if (idx.HasCollatedKeyColumns) continue;
            if (idx.WhereExpr != null) continue;
            if (idx.ColumnIndexes.Count >= 1 && idx.ColumnIndexes[0] == innerCol)
            { matchIdx = idx; break; }
        }
        if (matchIdx == null)
            return false;

        var b = ctx.Builder;

        int innerCursor = b.NextCursorSlot;
        b.AllocCursor(innerCursor + 1);
        int openReadDone = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
        b.ResolveLabel(openReadDone);

        int idxCsr = b.NextCursorSlot;
        b.AllocCursor(idxCsr + 1);
        int openIndexDone = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, openIndexDone);
        b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, matchIdx.Name);
        b.ResolveLabel(openIndexDone);

        ctx.PushInlineScope((innerAlias, innerTable, innerCursor));

        b.AddOp2(Opcode.Integer, 0, targetReg);
        int seenReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, seenReg);

        int keyReg = ctx.AllocTemp();
        CompileProbeKey(outerExpr!, keyReg, ctx, innerTable.Columns[innerCol]);

        int exitLabel = b.MakeLabel();
        b.AddOp2(Opcode.IsNull, keyReg, exitLabel);
        b.AddOp4Int(Opcode.SeekGE, idxCsr, exitLabel, keyReg, 1);

        int loopTop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, idxCsr, exitLabel, keyReg, 1);

        int rowidReg = ctx.AllocTemp();
        int nextLabel = b.MakeLabel();
        b.AddOp2(Opcode.IdxRowid, idxCsr, rowidReg);
        b.AddOp3(Opcode.NotExists, innerCursor, nextLabel, rowidReg);

        int valueReg = ctx.AllocTemp();
        Compile(resultExpr.Args[0], valueReg, ctx);
        b.AddOp2(Opcode.IsNull, valueReg, nextLabel);
        b.AddOp3(Opcode.Add, valueReg, targetReg, targetReg);
        b.AddOp2(Opcode.Integer, 1, seenReg);

        b.ResolveLabel(nextLabel);
        b.AddOp2(Opcode.Next, idxCsr, loopTop);

        b.ResolveLabel(exitLabel);
        int doneLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, seenReg, doneLabel);
        b.AddOp2(Opcode.Null, 0, targetReg);
        b.ResolveLabel(doneLabel);

        ctx.PopInlineScope();
        return true;
    }

    private static bool TryCompileScalarCountInline(Select innerSel, int targetReg, CompileContext ctx)
    {
        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;
        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;
        if (innerSel.GroupBy != null || innerSel.Having != null || innerSel.Limit != null) return false;
        if (innerSel.Columns.Count != 1 || innerSel.Where == null) return false;

        var resultExpr = innerSel.Columns[0].Expression;
        if (resultExpr?.Kind != ExprKind.Function) return false;
        if (!SqlIdentifier.Equals(resultExpr.Name, "COUNT")) return false;
        bool isCountStar = resultExpr.Args == null || resultExpr.Args.Count == 0
            || (resultExpr.Args.Count == 1 && (resultExpr.Args[0].Kind == ExprKind.Star
                || resultExpr.Args[0].Kind == ExprKind.Lit_Int));
        if (!isCountStar) return false;

        string innerAlias = fromItem.Alias ?? fromItem.TableName;
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(innerSel.Where, conjuncts);

        foreach (var conj in conjuncts)
        {
            if (!TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr))
                continue;

            IndexInfo? matchIdx = null;
            foreach (var idx in ctx.Schema.IndexesForTable(innerTable))
            {
                if (idx.HasCollatedKeyColumns) continue;
                if (idx.WhereExpr != null) continue;
                if (idx.ColumnIndexes.Count >= 1 && idx.ColumnIndexes[0] == innerCol)
                { matchIdx = idx; break; }
            }
            if (matchIdx == null) continue;

            var b = ctx.Builder;

            int innerCursor = b.NextCursorSlot;
            b.AllocCursor(innerCursor + 1);
            int openReadDone = b.MakeLabel();
            b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
            b.ResolveLabel(openReadDone);

            int idxCsr = b.NextCursorSlot;
            b.AllocCursor(idxCsr + 1);
            int openIndexDone = b.MakeLabel();
            b.AddOp2(Opcode.Once, b.Vdbe.NOp, openIndexDone);
            b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, matchIdx.Name);
            b.ResolveLabel(openIndexDone);

            b.AddOp2(Opcode.Integer, 0, targetReg);

            int keyReg = ctx.AllocTemp();
            CompileProbeKey(outerExpr!, keyReg, ctx, innerTable.Columns[innerCol]);

            ctx.PushInlineScope((innerAlias, innerTable, innerCursor));

            int exitLabel = b.MakeLabel();
            b.AddOp2(Opcode.IsNull, keyReg, exitLabel);
            b.AddOp4Int(Opcode.SeekGE, idxCsr, exitLabel, keyReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, idxCsr, exitLabel, keyReg, 1);

            int nextLabel = b.MakeLabel();
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, idxCsr, rowidReg);
            b.AddOp3(Opcode.NotExists, innerCursor, nextLabel, rowidReg);
            EmitResidualWhereCheck(conjuncts, conj, nextLabel, ctx);
            b.AddOp2(Opcode.AddImm, targetReg, 1);

            b.ResolveLabel(nextLabel);
            b.AddOp2(Opcode.Next, idxCsr, loopTop);

            b.ResolveLabel(exitLabel);
            ctx.PopInlineScope();
            return true;
        }

        {
            var b = ctx.Builder;
            int innerCursor = b.NextCursorSlot;
            b.AllocCursor(innerCursor + 1);
            int openReadDone = b.MakeLabel();
            b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
            SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
            b.ResolveLabel(openReadDone);

            ctx.PushInlineScope((innerAlias, innerTable, innerCursor));
            b.AddOp2(Opcode.Integer, 0, targetReg);
            int exitLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, innerCursor, exitLabel);
            int loopTop = b.Vdbe.NOp;
            int nextLabel = b.MakeLabel();
            int conditionReg = ctx.AllocTemp();
            Compile(innerSel.Where, conditionReg, ctx);
            b.AddOp2(Opcode.IfNot, conditionReg, nextLabel);
            b.AddOp2(Opcode.AddImm, targetReg, 1);
            b.ResolveLabel(nextLabel);
            b.AddOp2(Opcode.Next, innerCursor, loopTop);
            b.ResolveLabel(exitLabel);
            ctx.PopInlineScope();
            return true;
        }
    }

    private static bool TryCompileExistsInline(Select innerSel, bool negated, int targetReg, CompileContext ctx)
    {

        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        if (!ReturnsMatchingRowsUnchanged(innerSel)) return false;
        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;

        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;

        var b = ctx.Builder;
        string innerAlias = fromItem.Alias ?? fromItem.TableName;

        int innerCursor = b.NextCursorSlot;
        b.AllocCursor(innerCursor + 1);
        int openReadDone = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
        b.ResolveLabel(openReadDone);

        ctx.PushInlineScope((innerAlias, innerTable, innerCursor));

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
                    && innerCol >= 0
                    && innerCol < innerTable.Columns.Count
                    && QueryPlanningHelpers.IsIntegerPrimaryKey(innerTable.Columns[innerCol])
                    && !innerTable.WithoutRowid)
                {
                    int keyReg = ctx.AllocTemp();
                    CompileProbeKey(outerExpr!, keyReg, ctx, innerTable.Columns[innerCol]);
                    b.AddOp2(Opcode.MustBeInt, keyReg, notFoundLabel);
                    int notExistsOp = b.AddOp3(Opcode.NotExists, innerCursor, notFoundLabel, keyReg);
                    if (conjuncts.Count == 1)
                        b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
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
                foreach (var idx in ctx.Schema.IndexesForTable(innerTable))
                {
                    if (idx.HasCollatedKeyColumns) continue;
                    if (idx.WhereExpr != null) continue;
                    if (idx.ColumnIndexes.Count >= 1 && idx.ColumnIndexes[0] == innerCol)
                    {
                        matchIdx = idx; break;
                    }
                }
                if (matchIdx == null) continue;

                int idxCsr = b.NextCursorSlot;
                b.AllocCursor(idxCsr + 1);
                int openIndexDone = b.MakeLabel();
                b.AddOp2(Opcode.Once, b.Vdbe.NOp, openIndexDone);
                b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, matchIdx.Name);
                b.ResolveLabel(openIndexDone);

                int keyReg = ctx.AllocTemp(1);
                CompileProbeKey(outerExpr!, keyReg, ctx, innerTable.Columns[innerCol]);
                b.AddOp2(Opcode.IsNull, keyReg, notFoundLabel);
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

        ctx.PopInlineScope();
        return true;
    }

    private static bool TryEmitExistsJumpIfFalse(
        Expr expr,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var innerSel = expr.SubSelect;
        if (innerSel == null) return false;
        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        if (innerSel.Where == null || !ReturnsMatchingRowsUnchanged(innerSel)) return false;

        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;

        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;

        string innerAlias = fromItem.Alias ?? fromItem.TableName;
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(innerSel.Where, conjuncts);
        if (conjuncts.Count != 1)
            return false;

        var conj = conjuncts[0];
        if (!TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr) ||
            innerCol < 0 ||
            innerCol >= innerTable.Columns.Count ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(innerTable.Columns[innerCol]) ||
            innerTable.WithoutRowid ||
            outerExpr == null)
        {
            return false;
        }

        var b = ctx.Builder;

        int innerCursor = b.NextCursorSlot;
        b.AllocCursor(innerCursor + 1);
        int openReadDone = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
        b.ResolveLabel(openReadDone);

        int keyReg = ctx.AllocTemp();
        if (columnRegs != null)
            CompileWithColumnCache(outerExpr, keyReg, ctx, columnRegs);
        else
            CompileProbeKey(outerExpr, keyReg, ctx, innerTable.Columns[innerCol]);
        ForgetConvertedColumn(outerExpr, keyReg, Affinity.Integer, ctx, columnRegs);

        if (expr.Negated)
        {
            int notFoundLabel = b.MakeLabel();
            b.AddOp2(Opcode.MustBeInt, keyReg, notFoundLabel);
            int notExistsOp = b.AddOp3(Opcode.NotExists, innerCursor, notFoundLabel, keyReg);
            b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
            b.AddOp2(Opcode.Goto, 0, falseLabel);
            b.ResolveLabel(notFoundLabel);
        }
        else
        {
            b.AddOp2(Opcode.MustBeInt, keyReg, falseLabel);
            int notExistsOp = b.AddOp3(Opcode.NotExists, innerCursor, falseLabel, keyReg);
            b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
        }

        return true;
    }

    private static bool TryEmitExistsJumpIfTrue(
        Expr expr,
        int trueLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var innerSel = expr.SubSelect;
        if (innerSel == null) return false;
        if (innerSel.Prior != null) return false;
        if (innerSel.From.Count != 1) return false;
        if (innerSel.Where == null || !ReturnsMatchingRowsUnchanged(innerSel)) return false;

        var fromItem = innerSel.From[0];
        if (fromItem.TableName == null) return false;

        var innerTable = ctx.Schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main");
        if (innerTable == null || innerTable.RootPage <= 0) return false;
        if (innerTable.IsView || innerTable.IsFts5 || innerTable.IsRTree) return false;

        string innerAlias = fromItem.Alias ?? fromItem.TableName;
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(innerSel.Where, conjuncts);
        if (conjuncts.Count != 1)
            return false;

        var conj = conjuncts[0];
        if (!TryExtractInnerEqOuter(conj, innerAlias, innerTable, ctx, out var innerCol, out var outerExpr) ||
            innerCol < 0 ||
            innerCol >= innerTable.Columns.Count ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(innerTable.Columns[innerCol]) ||
            innerTable.WithoutRowid ||
            outerExpr == null)
        {
            return false;
        }

        var b = ctx.Builder;

        int innerCursor = b.NextCursorSlot;
        b.AllocCursor(innerCursor + 1);
        int openReadDone = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, openReadDone);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, innerCursor, innerTable.RootPage, innerTable);
        b.ResolveLabel(openReadDone);

        int keyReg = ctx.AllocTemp();
        if (columnRegs != null)
            CompileWithColumnCache(outerExpr, keyReg, ctx, columnRegs);
        else
            CompileProbeKey(outerExpr, keyReg, ctx, innerTable.Columns[innerCol]);
        ForgetConvertedColumn(outerExpr, keyReg, Affinity.Integer, ctx, columnRegs);

        int notFoundLabel = b.MakeLabel();
        b.AddOp2(Opcode.MustBeInt, keyReg, notFoundLabel);
        int notExistsOp = b.AddOp3(Opcode.NotExists, innerCursor, notFoundLabel, keyReg);
        b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
        b.AddOp2(Opcode.Goto, 0, trueLabel);
        b.ResolveLabel(notFoundLabel);

        return true;
    }

    private static int endLabelDispatch(int foundLabel) => foundLabel;

    private static void CollectAndConjuncts(Expr e, List<Expr> sink)
    {
        if (e.Kind == ExprKind.Binary && SqlIdentifier.Equals(e.Name, "AND")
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
        if (TryAsInnerCol(lhs, innerAlias, innerTable, out var col1) && !ReferencesInner(rhs, innerAlias, innerTable) &&
            IndexColumnServesComparison(innerTable.Columns[col1], rhs, ctx))
        { innerCol = col1; outerExpr = rhs; return true; }
        if (TryAsInnerCol(rhs, innerAlias, innerTable, out var col2) && !ReferencesInner(lhs, innerAlias, innerTable) &&
            IndexColumnServesComparison(innerTable.Columns[col2], lhs, ctx))
        { innerCol = col2; outerExpr = lhs; return true; }
        return false;
    }

    private static bool TryAsInnerCol(Expr e, string innerAlias, TableInfo innerTable, out int colIdx)
    {
        colIdx = -1;
        if (e.Kind != ExprKind.Column) return false;
        if (e.TableName != null && !SqlIdentifier.Equals(e.TableName, innerAlias))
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
            return SqlIdentifier.Equals(e.TableName, innerAlias);
        }
        if (e.Kind == ExprKind.Rowid)
            return e.TableName == null || SqlIdentifier.Equals(e.TableName, innerAlias);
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
