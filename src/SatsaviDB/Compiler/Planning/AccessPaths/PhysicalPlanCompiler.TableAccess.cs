using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class TableAccessEmitter
    {
        private readonly PhysicalCompileSession _session;

        public TableAccessEmitter(PhysicalCompileSession session)
        {
            _session = session;
        }

        private VdbeBuilder Builder => _session.Builder;

        public void EmitTableProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            int endLabel = Builder.MakeLabel();
            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            Expr? where = select.Where;
            if (TryExtractFtsMatchForTable(where, table, out var ftsQuery, out var residual))
            {
                int queryReg = ctx.AllocTemp();
                ExprCompiler.Compile(ftsQuery!, queryReg, ctx);
                Builder.AddOp4Str(Opcode.FtsScan, cursor, queryReg, 0, table.Name);
                where = residual;
            }
            Builder.AddOp2(Opcode.Rewind, cursor, endLabel);
            int loopTop = Builder.Vdbe.NOp;
            int skipRowLabel = Builder.MakeLabel();

            if (where != null)
            {
                if (!ExprCompiler.TryEmitJumpIfFalse(where, skipRowLabel, ctx))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(where, condReg, ctx);
                    Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, cursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.AddOp2(Opcode.Next, cursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitRowidSeekProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            int rowidReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            Builder.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

            int skipRowLabel = Builder.MakeLabel();
            if (select.Where != null && accessPath.RemainingTerms.Count > 0)
            {
                var residual = BuildResidualPredicate(select.Where, accessPath.UsedTerms);
                if (residual != null && !ExprCompiler.TryEmitJumpIfFalse(residual, skipRowLabel, ctx))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(residual, condReg, ctx);
                    Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, cursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitRowidRangeProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            bool reverseRangeScan = needsSort && CanUseReverseRowidRangeOrder(select, table, accessPath);
            if (reverseRangeScan)
                needsSort = false;

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);

            int loopTop = EmitRowidRangePosition(accessPath, cursor, ctx, Builder, endLabel, reverseRangeScan);

            int skipRowLabel = Builder.MakeLabel();
            if (select.Where != null)
            {
                var residual = BuildResidualPredicate(select.Where, accessPath.UsedTerms);
                if (residual != null && !ExprCompiler.TryEmitJumpIfFalse(residual, skipRowLabel, ctx))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(residual, condReg, ctx);
                    Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, cursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, cursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }
    }

    private static bool TryExtractFtsMatchForTable(
        Expr? where,
        TableInfo table,
        out Expr? query,
        out Expr? residual)
    {
        query = null;
        residual = where;
        if (where == null || !table.IsFts5)
            return false;

        if (IsFtsMatchForTable(where, table))
        {
            query = where.Args![1];
            residual = null;
            return true;
        }

        if (where.Kind != ExprKind.Binary ||
            !string.Equals(where.Name, "AND", StringComparison.OrdinalIgnoreCase) ||
            where.Args?.Count != 2)
        {
            return false;
        }

        if (TryExtractFtsMatchForTable(where.Args[0], table, out query, out var leftResidual))
        {
            residual = CombineFtsResidual(leftResidual, where.Args[1]);
            return true;
        }
        if (TryExtractFtsMatchForTable(where.Args[1], table, out query, out var rightResidual))
        {
            residual = CombineFtsResidual(where.Args[0], rightResidual);
            return true;
        }
        return false;
    }

    private static bool IsFtsMatchForTable(Expr expr, TableInfo table)
    {
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "MATCH", StringComparison.OrdinalIgnoreCase) ||
            expr.Args?.Count != 2 ||
            expr.Args[0].Kind != ExprKind.Column)
            return false;

        var lhs = expr.Args[0];
        return string.Equals(table.Name, lhs.Name, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(table.Name, lhs.TableName, StringComparison.OrdinalIgnoreCase);
    }

    private static Expr? CombineFtsResidual(Expr? left, Expr? right)
    {
        if (left == null) return right;
        if (right == null) return left;
        return new Expr
        {
            Kind = ExprKind.Binary,
            Name = "AND",
            Args = new List<Expr> { left, right }
        };
    }

    private static int EmitRowidRangePosition(
        QueryPlan accessPath,
        int cursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseRangeScan = false)
    {
        if (reverseRangeScan)
        {
            if (accessPath.UpperBound != null)
            {
                int reverseUpperReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, reverseUpperReg, ctx);
                b.AddOp4Int(accessPath.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT, cursor, endLabel, reverseUpperReg, 1);
            }
            else
            {
                b.AddOp2(Opcode.Last, cursor, endLabel);
            }

            int reverseLoopTop = b.Vdbe.NOp;
            if (accessPath.LowerBound != null)
            {
                int lowerReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
                int reverseCurrentRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, cursor, reverseCurrentRowidReg);
                var stopOpcode = accessPath.LowerOp == ">=" ? Opcode.Lt : Opcode.Le;
                b.AddOp3(stopOpcode, reverseCurrentRowidReg, endLabel, lowerReg);
            }

            return reverseLoopTop;
        }

        if (accessPath.LowerBound != null)
        {
            int lowerReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
            b.AddOp4Int(accessPath.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, cursor, endLabel, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
        }

        int upperReg = -1;
        if (accessPath.UpperBound != null)
        {
            upperReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg, ctx);
        }

        int loopTop = b.Vdbe.NOp;
        int currentRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Rowid, cursor, currentRowidReg);
        if (upperReg >= 0)
        {
            var stopOpcode = accessPath.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(stopOpcode, currentRowidReg, endLabel, upperReg);
        }

        return loopTop;
    }
}
