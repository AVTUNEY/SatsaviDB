using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void EmitHavingAndResult(Select sel, int resultBase, int nCols,
                                             int skipTarget, CompileContext ctx, VdbeBuilder b,
                                             Dictionary<string, int>? havingMap = null,
                                             int aggOutSorterCur = -1, int nAggOrderBy = 0,
                                             int aggOutSortBase = -1,
                                             List<OrderByItem>? orderBy = null,
                                             int limitReg = -1,
                                             int offsetReg = -1,
                                             Dictionary<Expr, int>? havingExprMap = null)
    {
        void EmitOutput()
        {
            if (aggOutSorterCur >= 0)
            {
                var savedMap = ctx.HavingResultMap;
                var savedExprMap = ctx.HavingResultExprMap;
                ctx.HavingResultMap = havingMap;
                ctx.HavingResultExprMap = havingExprMap;
                for (int k = 0; k < nAggOrderBy; k++)
                    ExprCompiler.Compile(orderBy![k].Expr, aggOutSortBase + k, ctx);
                ctx.HavingResultMap = savedMap;
                ctx.HavingResultExprMap = savedExprMap;
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
            }
            else
            {
                if (limitReg >= 0)
                    b.AddOp2(Opcode.IfNot, limitReg, skipTarget);
                int offsetSkipLabel = 0;
                if (offsetReg >= 0)
                {
                    int dontSkip = b.MakeLabel();
                    offsetSkipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, offsetSkipLabel);
                    b.ResolveLabel(dontSkip);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, skipTarget);
                if (offsetReg >= 0)
                    b.ResolveLabel(offsetSkipLabel);
            }
        }

        if (sel.Having != null)
        {
            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = havingMap;
            ctx.HavingResultExprMap = havingExprMap;
            int hav = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Having, hav, ctx);
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;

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

    private static void AddHavingResultMapping(
        Dictionary<string, int> map,
        Dictionary<Expr, int>? exprMap,
        Expr? expr,
        int register)
    {
        if (expr == null)
            return;

        map[StatementSerializer.ExprToSql(expr)] = register;
        if (exprMap != null)
            exprMap[expr] = register;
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
            string? tableStar = TableStarName(rc);
            if (tableStar != null)
            {
                var entry = ctx.Tables.Find(t =>
                    SqlIdentifier.Equals(t.Alias, tableStar) ||
                    SqlIdentifier.Equals(t.Table.Name, tableStar));
                if (entry != default)
                    AddQualifiedColumns(result, tableStar, entry.Table);
                else
                    result.Add(rc);
            }
            else if (rc.IsStar || rc.Expression?.Kind == ExprKind.Star)
            {
                foreach (var (alias, table, _) in ctx.Tables)
                    AddQualifiedColumns(result, alias ?? table.Name, table);

                if (ctx.Tables.Count == 0)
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

    internal static string? TableStarName(ResultColumn column)
        => column.TableStar ?? (column.Expression?.Kind == ExprKind.Star ? column.Expression.TableName : null);

    private static void AddQualifiedColumns(List<ResultColumn> result, string qualifier, TableInfo table)
    {
        foreach (var col in table.Columns)
            result.Add(new ResultColumn
            {
                Expression = new Expr { Kind = ExprKind.Column, TableName = qualifier, Name = col.Name },
                Alias = col.Name,
            });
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
            if (oi.Expr.Kind == ExprKind.Lit_Int)
            {
                long ordinal = oi.Expr.IntVal;
                if (ordinal >= 1 && ordinal <= resultExprs.Count && resultExprs[(int)ordinal - 1].Expression != null)
                    oi.Expr = resultExprs[(int)ordinal - 1].Expression!;
                continue;
            }

            if (oi.Expr.Kind != ExprKind.Column || oi.Expr.TableName != null) continue;
            string name = oi.Expr.Name ?? "";
            for (int i = 0; i < resultExprs.Count; i++)
            {
                var rc = resultExprs[i];
                if (rc.Alias != null && SqlIdentifier.Equals(rc.Alias, name)
                    && rc.Expression != null)
                {
                    oi.Expr = rc.Expression;
                    break;
                }
            }
        }
    }

    private static bool AggregateOrderByMatchesGroupBy(List<Expr>? groupBy, List<OrderByItem>? orderBy)
    {
        if (groupBy == null || orderBy == null || groupBy.Count == 0 || orderBy.Count == 0 || orderBy.Count > groupBy.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Desc)
                return false;

            if (!ExpressionText.Same(StatementSerializer.ExprToSql(orderBy[i].Expr),
                    StatementSerializer.ExprToSql(groupBy[i])))
            {
                return false;
            }
        }

        return true;
    }

    private static void ResolveGroupByOrdinals(List<Expr>? groupBy, List<ResultColumn> resultExprs)
    {
        if (groupBy == null) return;
        for (int i = 0; i < groupBy.Count; i++)
        {
            var expr = groupBy[i];
            if (expr.Kind != ExprKind.Lit_Int)
                continue;

            long ordinal = expr.IntVal;
            if (ordinal < 1 || ordinal > resultExprs.Count)
                throw new SatsaviException(
                    $"{CompoundOrdering.Ordinal(i + 1)} GROUP BY term out of range - should be between 1 and {resultExprs.Count}", ResultCode.Error);

            var resultExpr = resultExprs[(int)ordinal - 1].Expression;
            if (resultExpr != null)
                groupBy[i] = resultExpr;
        }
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
        var rowContext = table == null
            ? ctx
            : new CompileContext(ctx)
            {
                RowBaseReg = baseReg,
                RowRowidReg = rowidReg,
                RowTable = table,
                RowTableName = ctx.Tables.Count > 0 ? ctx.Tables[0].Alias ?? table.Name : table.Name,
            };
        int firstOp = b.Vdbe.NOp;
        for (int ri = 0; ri < nRet; ri++)
        {
            var rc = returning[ri];
            if (rc.Expression == null)
            {
                b.AddOp2(Opcode.Null, 0, retBase + ri);
                continue;
            }

            if (rc.Expression.Kind == ExprKind.Column && table != null)
            {
                int colIdx = table.ColumnIndex(rc.Expression.Name ?? "");
                if (colIdx >= 0 && colIdx < nCols)
                {
                    b.AddOp2(Opcode.SCopy, baseReg + colIdx, retBase + ri);
                    continue;
                }
            }

            ExprCompiler.Compile(rc.Expression, retBase + ri, rowContext);
        }
        ReturnedRows.EvaluateSubqueriesForEachRow(b, firstOp);
        ReturnedRows.EmitStore(retBase, nRet, ctx);
    }

    internal static bool ExprReferencesColumn(Expr? e, string colName)
    {
        if (e == null) return false;
        if (e.Kind == ExprKind.Column &&
            SqlIdentifier.Equals(e.Name, colName))
            return true;
        if (e.LeftExpr != null && ExprReferencesColumn(e.LeftExpr, colName)) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (ExprReferencesColumn(a, colName)) return true;
        return false;
    }
}
