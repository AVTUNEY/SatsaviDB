using System;
using System.Collections.Generic;
using System.Text;

namespace SatsaviDB.Compiler;

internal static class StatementSerializer
{
    public static string ToSql(Statement stmt) => stmt switch
    {
        InsertStmt ins => InsertToSql(ins),
        UpdateStmt upd => UpdateToSql(upd),
        DeleteStmt del => DeleteToSql(del),
        Select sel => SelectToSql(sel),
        _ => throw new NotSupportedException($"Cannot serialize {stmt.GetType().Name} to SQL")
    };

    private static string InsertToSql(InsertStmt ins)
    {
        var sb = new StringBuilder("INSERT");
        if (ins.OnConflict == ConflictClause.Replace) sb.Append(" OR REPLACE");
        else if (ins.OnConflict == ConflictClause.Ignore) sb.Append(" OR IGNORE");
        sb.Append($" INTO {Q(ins.Schema != null ? ins.Schema + "." + ins.Table : ins.Table)}");
        if (ins.Columns != null && ins.Columns.Count > 0)
            sb.Append($" ({string.Join(", ", ins.Columns)})");
        if (ins.Values != null)
        {
            sb.Append(" VALUES ");
            for (int _ri = 0; _ri < ins.Values.Count; _ri++)
            {
                if (_ri > 0) sb.Append(", ");
                sb.Append('(');
                AppendJoined(sb, ins.Values[_ri], ExprToSql);
                sb.Append(')');
            }
        }
        return sb.ToString();
    }

    private static string UpdateToSql(UpdateStmt upd)
    {
        var sb = new StringBuilder($"UPDATE {Q(upd.Table)} SET ");
        AppendJoined(sb, upd.Sets, s => $"{s.Col} = {ExprToSql(s.Val)}");
        if (upd.Where != null) sb.Append($" WHERE {ExprToSql(upd.Where)}");
        return sb.ToString();
    }

    private static string DeleteToSql(DeleteStmt del)
    {
        var sb = new StringBuilder($"DELETE FROM {Q(del.Table)}");
        if (del.Where != null) sb.Append($" WHERE {ExprToSql(del.Where)}");
        return sb.ToString();
    }

    public static string ExprToSql(Expr? e)
    {
        if (e == null) return "NULL";
        return e.Kind switch
        {
            ExprKind.Lit_Null => "NULL",
            ExprKind.Lit_Int => e.IntVal.ToString(),
            ExprKind.Lit_Float => e.FloatVal.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ExprKind.Lit_String => "'" + (e.StrVal ?? "").Replace("'", "''") + "'",
            ExprKind.Lit_Blob => $"X'{(e.StrVal ?? "")}'",
            ExprKind.Column => e.TableName != null ? $"{e.TableName}.{e.Name}" : e.Name ?? "?",
            ExprKind.Star => "*",
            ExprKind.Rowid => "rowid",
            ExprKind.Binary => $"({ExprToSql(e.Args?[0])} {e.Name} {ExprToSql(e.Args?[1])})",
            ExprKind.Unary => $"({e.Name} {ExprToSql(e.Args?[0])})",
            ExprKind.Function => BuildFunctionSql(e),
            ExprKind.Variable => e.VarName ?? $"?{e.VarNumber}",
            ExprKind.IsNull => $"({ExprToSql(e.Args?[0])} IS NULL)",
            ExprKind.IsNotNull => $"({ExprToSql(e.Args?[0])} IS NOT NULL)",
            ExprKind.Between => $"({ExprToSql(e.Args?[0])} BETWEEN {ExprToSql(e.Args?[1])} AND {ExprToSql(e.Args?[2])})",
            ExprKind.In_List => BuildInListSql(e),
            ExprKind.In_Select => $"({ExprToSql(e.Args?[0])} IN ({SelectToSql(e.SubSelect!)}))",
            ExprKind.Subquery => $"({SelectToSql(e.SubSelect!)})",
            ExprKind.Exists => $"EXISTS ({SelectToSql(e.SubSelect!)})",
            ExprKind.Cast => $"CAST({ExprToSql(e.Args?[0])} AS {e.Name})",
            ExprKind.Like => $"({ExprToSql(e.Args?[0])} LIKE {ExprToSql(e.Args?[1])})",
            ExprKind.Glob => $"({ExprToSql(e.Args?[0])} GLOB {ExprToSql(e.Args?[1])})",
            ExprKind.Raise => $"RAISE({e.RaiseHow.ToString().ToUpper()}{(e.StrVal != null ? ", '" + e.StrVal + "'" : "")})",
            ExprKind.Case => BuildCaseSql(e),
            _ => e.StrVal ?? e.Name ?? "?"
        };
    }

    private static string BuildInListSql(Expr e)
    {
        var sb = new StringBuilder("(").Append(ExprToSql(e.Args?[0])).Append(" IN (");
        if (e.Args != null)
            for (int _i = 1; _i < e.Args.Count; _i++)
            {
                if (_i > 1) sb.Append(", ");
                sb.Append(ExprToSql(e.Args[_i]));
            }
        return sb.Append("))").ToString();
    }

    private static string BuildCaseSql(Expr e)
    {
        var sb = new StringBuilder("CASE");
        if (e.LeftExpr != null) sb.Append(' ').Append(ExprToSql(e.LeftExpr));
        IReadOnlyList<Expr> args = e.Args is null ? Array.Empty<Expr>() : e.Args;
        bool hasElse = args.Count % 2 == 1;
        int nPairs = hasElse ? args.Count - 1 : args.Count;
        for (int i = 0; i < nPairs; i += 2)
            sb.Append(" WHEN ").Append(ExprToSql(args[i])).Append(" THEN ").Append(ExprToSql(args[i + 1]));
        if (hasElse) sb.Append(" ELSE ").Append(ExprToSql(args[args.Count - 1]));
        sb.Append(" END");
        return sb.ToString();
    }

    private static string BuildFunctionSql(Expr e)
    {
        var sb = new StringBuilder();
        sb.Append(e.Name).Append('(');
        if (e.Args != null) AppendJoined(sb, e.Args, ExprToSql);
        sb.Append(')');
        if (e.Over != null)
        {
            sb.Append(" OVER (");
            bool needSpace = false;
            if (e.Over.PartitionBy?.Count > 0)
            {
                sb.Append("PARTITION BY ");
                AppendJoined(sb, e.Over.PartitionBy, ExprToSql);
                needSpace = true;
            }
            if (e.Over.OrderBy?.Count > 0)
            {
                if (needSpace) sb.Append(' ');
                sb.Append("ORDER BY ");
                AppendJoined(sb, e.Over.OrderBy, o => ExprToSql(o.Expr) + (o.Desc ? " DESC" : ""));
                needSpace = true;
            }
            if (e.Over.FrameType != WindowFrameType.Range ||
                e.Over.FrameStart != WindowFrameBound.UnboundedPreceding ||
                e.Over.FrameEnd != WindowFrameBound.CurrentRow)
            {
                if (needSpace) sb.Append(' ');
                string ft = e.Over.FrameType == WindowFrameType.Rows ? "ROWS" : "RANGE";
                sb.Append(ft).Append(' ').Append(FrameBoundToSql(e.Over.FrameStart, e.Over.FrameStartOffset));
                if (e.Over.FrameEnd != WindowFrameBound.CurrentRow)
                    sb.Append(" AND ").Append(FrameBoundToSql(e.Over.FrameEnd, e.Over.FrameEndOffset));
            }
            sb.Append(')');
        }
        return sb.ToString();
    }

    private static string FrameBoundToSql(WindowFrameBound bound, Expr? offset) => bound switch
    {
        WindowFrameBound.UnboundedPreceding => "UNBOUNDED PRECEDING",
        WindowFrameBound.Preceding => (offset != null ? ExprToSql(offset) : "1") + " PRECEDING",
        WindowFrameBound.CurrentRow => "CURRENT ROW",
        WindowFrameBound.Following => (offset != null ? ExprToSql(offset) : "1") + " FOLLOWING",
        WindowFrameBound.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        _ => "CURRENT ROW"
    };

    public static string SelectToSql(Select sel)
    {
        var sb = new StringBuilder();
        AppendSelectBranch(sb, sel);
        return sb.ToString();
    }

    public static string SelectBranchToSql(Select sel)
    {
        var sb = new StringBuilder();
        AppendOneBranch(sb, sel);
        return sb.ToString();
    }

    public static string CteToSql(CteDefinition cte)
    {
        var sb = new StringBuilder(cte.Name);
        if (cte.ColumnNames is { Count: > 0 })
        {
            sb.Append('(');
            AppendJoined(sb, cte.ColumnNames, static name => name);
            sb.Append(')');
        }

        sb.Append(" AS (")
            .Append(SelectToSql(cte.Body))
            .Append(')');
        return sb.ToString();
    }

    private static void AppendSelectBranch(StringBuilder sb, Select sel)
    {
        if (sel.Prior != null)
        {
            AppendSelectBranch(sb, sel.Prior);
            sb.Append(sel.CompoundOp switch
            {
                CompoundOp.Union => " UNION ",
                CompoundOp.UnionAll => " UNION ALL ",
                CompoundOp.Intersect => " INTERSECT ",
                CompoundOp.Except => " EXCEPT ",
                _ => " UNION "
            });
        }
        AppendOneBranch(sb, sel);
    }

    private static void AppendOneBranch(StringBuilder sb, Select sel)
    {
        sb.Append("SELECT ");
        if (sel.Distinct) sb.Append("DISTINCT ");
        AppendJoined(sb, sel.Columns, c =>
        {
            string expr = ExprToSql(c.Expression);
            return c.Alias != null ? $"{expr} AS {c.Alias}" : expr;
        });

        if (sel.From.Count > 0)
        {
            sb.Append(" FROM ");
            for (int i = 0; i < sel.From.Count; i++)
            {
                var f = sel.From[i];
                if (i > 0)
                {
                    if ((f.Join & JoinType.Left) != 0) sb.Append(" LEFT JOIN ");
                    else if (f.Join != JoinType.None) sb.Append(" JOIN ");
                    else sb.Append(", ");
                }
                if (f.SubSelect != null) sb.Append($"({SelectToSql(f.SubSelect)})");
                else sb.Append(f.TableName!);
                if (f.Alias != null) sb.Append($" AS {f.Alias}");
                if (f.JoinOn != null) sb.Append($" ON {ExprToSql(f.JoinOn)}");
                else if (f.JoinUsing?.Count > 0)
                    sb.Append($" USING ({string.Join(", ", f.JoinUsing)})");
            }
        }
        if (sel.Where != null) sb.Append($" WHERE {ExprToSql(sel.Where)}");
        if (sel.GroupBy?.Count > 0)
        {
            sb.Append(" GROUP BY ");
            AppendJoined(sb, sel.GroupBy, ExprToSql);
        }
        if (sel.Having != null) sb.Append($" HAVING {ExprToSql(sel.Having)}");
        if (sel.OrderBy?.Count > 0)
        {
            sb.Append(" ORDER BY ");
            AppendJoined(sb, sel.OrderBy, o => ExprToSql(o.Expr) + (o.Desc ? " DESC" : ""));
        }
        if (sel.Limit != null) sb.Append($" LIMIT {ExprToSql(sel.Limit)}");
        if (sel.WithTies) sb.Append(" WITH TIES");
        if (sel.Offset != null) sb.Append($" OFFSET {ExprToSql(sel.Offset)}");
    }

    private static string Q(string name) => name.Contains('.') ? name : name;

    private static void AppendJoined<T>(StringBuilder sb, List<T> list, Func<T, string> selector)
    {
        for (int _j = 0; _j < list.Count; _j++)
        {
            if (_j > 0) sb.Append(", ");
            sb.Append(selector(list[_j]));
        }
    }
}
