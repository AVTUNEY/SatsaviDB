using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SatsaviDB.Infrastructure.Common;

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

    public static string ResultName(ResultColumn column)
        => column.Alias ??
           (column.Expression is { Kind: ExprKind.Column, Name: { } name } ? name : ExprToSql(column.Expression));

    public static string ExprToSql(Expr? e)
    {
        var sb = new StringBuilder();
        AppendExpr(sb, e);
        return sb.ToString();
    }

    public static string SelectToSql(Select sel)
    {
        var sb = new StringBuilder();
        AppendSelect(sb, sel);
        return sb.ToString();
    }

    public static string SelectWithCtesToSql(List<CteDefinition>? outerCtes, Select sel)
    {
        if (outerCtes is not { Count: > 0 })
            return SelectToSql(sel);
        var ctes = new List<CteDefinition>(outerCtes);
        if (sel.Ctes != null)
            ctes.AddRange(sel.Ctes);
        var sb = new StringBuilder();
        AppendWith(sb, ctes);
        AppendCompound(sb, sel);
        return sb.ToString();
    }

    public static string SelectBranchToSql(Select sel, List<CteDefinition>? compoundCtes = null)
    {
        var sb = new StringBuilder();
        AppendWith(sb, compoundCtes);
        AppendOneBranch(sb, sel);
        return sb.ToString();
    }

    public static string CteToSql(CteDefinition cte)
    {
        var sb = new StringBuilder();
        AppendCte(sb, cte);
        return sb.ToString();
    }

    public static string QuoteIdentifier(string name)
    {
        if (IsBareIdentifier(name))
            return name;
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static bool IsBareIdentifier(string name)
    {
        if (name.Length == 0 || Tokenizer.IsKeyword(name))
            return false;
        char first = name[0];
        if (!(char.IsAsciiLetter(first) || first == '_'))
            return false;
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$'))
                return false;
        }
        return true;
    }

    private static string InsertToSql(InsertStmt ins)
    {
        var sb = new StringBuilder();
        AppendWith(sb, ins.Ctes);
        sb.Append("INSERT");
        AppendConflict(sb, ins.OnConflict);
        sb.Append(" INTO ");
        AppendQualifiedName(sb, ins.Schema, ins.Table);
        if (ins.Alias != null)
            sb.Append(" AS ").Append(QuoteIdentifier(ins.Alias));
        if (ins.Columns is { Count: > 0 })
        {
            sb.Append(" (");
            AppendJoined(sb, ins.Columns, QuoteIdentifier);
            sb.Append(')');
        }

        if (ins.DefaultValues)
        {
            sb.Append(" DEFAULT VALUES");
        }
        else if (ins.SelectSource != null)
        {
            sb.Append(' ');
            AppendSelect(sb, ins.SelectSource);
        }
        else if (ins.Values != null)
        {
            sb.Append(" VALUES ");
            for (int row = 0; row < ins.Values.Count; row++)
            {
                if (row > 0) sb.Append(", ");
                sb.Append('(');
                AppendExprList(sb, ins.Values[row]);
                sb.Append(')');
            }
        }

        AppendUpsert(sb, ins);
        AppendReturning(sb, ins.Returning);
        return sb.ToString();
    }

    private static void AppendUpsert(StringBuilder sb, InsertStmt ins)
    {
        foreach (UpsertClause clause in ins.Upserts)
        {
            sb.Append(" ON CONFLICT");
            if (clause.Target != null)
            {
                sb.Append(" (");
                AppendJoined(sb, clause.Target.ConvertAll(ExprToSql), static text => text);
                sb.Append(')');
                AppendClause(sb, " WHERE ", clause.TargetWhere);
            }

            if (clause.DoNothing)
            {
                sb.Append(" DO NOTHING");
                continue;
            }

            sb.Append(" DO UPDATE SET ");
            AppendAssignments(sb, clause.Sets!);
            AppendClause(sb, " WHERE ", clause.Where);
        }
    }

    private static string UpdateToSql(UpdateStmt upd)
    {
        var sb = new StringBuilder();
        AppendWith(sb, upd.Ctes);
        sb.Append("UPDATE");
        AppendConflict(sb, upd.OnConflict);
        sb.Append(' ');
        AppendQualifiedName(sb, upd.Schema, upd.Table);
        if (upd.Alias != null)
            sb.Append(" AS ").Append(QuoteIdentifier(upd.Alias));
        sb.Append(" SET ");
        AppendAssignments(sb, upd.Sets);
        if (upd.From is { Count: > 0 })
        {
            sb.Append(" FROM ");
            AppendFrom(sb, upd.From);
        }
        AppendClause(sb, " WHERE ", upd.Where);
        AppendOrderBy(sb, upd.OrderBy);
        AppendLimit(sb, upd.Limit, upd.Offset, withTies: false);
        AppendReturning(sb, upd.Returning);
        return sb.ToString();
    }

    private static string DeleteToSql(DeleteStmt del)
    {
        var sb = new StringBuilder();
        AppendWith(sb, del.Ctes);
        sb.Append("DELETE FROM ");
        AppendQualifiedName(sb, del.Schema, del.Table);
        if (del.Alias != null)
            sb.Append(" AS ").Append(QuoteIdentifier(del.Alias));
        AppendClause(sb, " WHERE ", del.Where);
        AppendOrderBy(sb, del.OrderBy);
        AppendLimit(sb, del.Limit, del.Offset, withTies: false);
        AppendReturning(sb, del.Returning);
        return sb.ToString();
    }

    private static void AppendConflict(StringBuilder sb, ConflictClause conflict)
    {
        string? keyword = conflict switch
        {
            ConflictClause.Rollback => "ROLLBACK",
            ConflictClause.Abort => "ABORT",
            ConflictClause.Fail => "FAIL",
            ConflictClause.Ignore => "IGNORE",
            ConflictClause.Replace => "REPLACE",
            _ => null,
        };
        if (keyword != null)
            sb.Append(" OR ").Append(keyword);
    }

    private static void AppendAssignments(StringBuilder sb, List<(string Col, Expr Val)> assignments)
    {
        for (int i = 0; i < assignments.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(QuoteIdentifier(assignments[i].Col)).Append(" = ");
            AppendExpr(sb, assignments[i].Val);
        }
    }

    private static void AppendReturning(StringBuilder sb, List<ResultColumn>? returning)
    {
        if (returning is not { Count: > 0 })
            return;
        sb.Append(" RETURNING ");
        AppendResultColumns(sb, returning);
    }

    private static void AppendQualifiedName(StringBuilder sb, string? schema, string name)
    {
        if (schema != null)
            sb.Append(QuoteIdentifier(schema)).Append('.');
        sb.Append(QuoteIdentifier(name));
    }

    private static void AppendExpr(StringBuilder sb, Expr? e)
    {
        if (e == null)
        {
            sb.Append("NULL");
            return;
        }

        if (e.Collation != null)
        {
            sb.Append('(');
            AppendExprWithoutCollation(sb, e);
            sb.Append(" COLLATE ").Append(QuoteIdentifier(e.Collation)).Append(')');
            return;
        }

        AppendExprWithoutCollation(sb, e);
    }

    private static void AppendExprWithoutCollation(StringBuilder sb, Expr e)
    {
        switch (e.Kind)
        {
            case ExprKind.Lit_Null:
                sb.Append("NULL");
                break;
            case ExprKind.Lit_Int:
                AppendInteger(sb, e.IntVal);
                break;
            case ExprKind.Lit_Float:
                AppendReal(sb, e.FloatVal);
                break;
            case ExprKind.Lit_String:
                AppendStringLiteral(sb, e.StrVal ?? string.Empty);
                break;
            case ExprKind.Lit_Blob:
                sb.Append("X'").Append(e.StrVal ?? string.Empty).Append('\'');
                break;
            case ExprKind.Column:
                if (e.SchemaName != null && e.TableName != null)
                    sb.Append(QuoteIdentifier(e.SchemaName)).Append('.');
                if (e.TableName != null)
                    sb.Append(QuoteIdentifier(e.TableName)).Append('.');
                sb.Append(e is { DoubleQuoted: true, TableName: null, Name: { } quoted }
                    ? "\"" + quoted.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
                    : QuoteIdentifier(e.Name ?? string.Empty));
                break;
            case ExprKind.Star:
                if (e.TableName != null)
                    sb.Append(QuoteIdentifier(e.TableName)).Append('.');
                sb.Append('*');
                break;
            case ExprKind.Rowid:
                sb.Append("rowid");
                break;
            case ExprKind.Binary:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(' ').Append(e.Name).Append(' ');
                AppendExpr(sb, Arg(e, 1));
                sb.Append(')');
                break;
            case ExprKind.Unary when e.Name == "+":
                sb.Append('+');
                AppendExpr(sb, Arg(e, 0));
                break;
            case ExprKind.Unary:
                sb.Append('(').Append(e.Name).Append(' ');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(')');
                break;
            case ExprKind.Function:
                AppendFunction(sb, e);
                break;
            case ExprKind.Variable:
                sb.Append(e.VarNumber > 0 ? "?" + e.VarNumber.ToString(CultureInfo.InvariantCulture) : e.VarName ?? "?");
                OuterColumnMarker.Append(sb, e);
                break;
            case ExprKind.IsNull:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(" IS NULL)");
                break;
            case ExprKind.IsNotNull:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(" IS NOT NULL)");
                break;
            case ExprKind.Between:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(e.Negated ? " NOT BETWEEN " : " BETWEEN ");
                AppendExpr(sb, Arg(e, 1));
                sb.Append(" AND ");
                AppendExpr(sb, Arg(e, 2));
                sb.Append(')');
                break;
            case ExprKind.In_List:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(e.Negated ? " NOT IN (" : " IN (");
                if (e.Args != null)
                {
                    for (int i = 1; i < e.Args.Count; i++)
                    {
                        if (i > 1) sb.Append(", ");
                        AppendExpr(sb, e.Args[i]);
                    }
                }
                sb.Append("))");
                break;
            case ExprKind.In_Select:
                sb.Append('(');
                AppendExpr(sb, Arg(e, 0));
                sb.Append(e.Negated ? " NOT IN (" : " IN (");
                AppendSelect(sb, e.SubSelect!);
                sb.Append("))");
                break;
            case ExprKind.Subquery:
                sb.Append('(');
                AppendSelect(sb, e.SubSelect!);
                sb.Append(')');
                break;
            case ExprKind.Exists:
                sb.Append(e.Negated ? "(NOT EXISTS (" : "(EXISTS (");
                AppendSelect(sb, e.SubSelect!);
                sb.Append("))");
                break;
            case ExprKind.Cast:
                sb.Append("CAST(");
                AppendExpr(sb, Arg(e, 0));
                sb.Append(" AS ").Append(QuoteIdentifier(e.CastType ?? "BLOB")).Append(')');
                break;
            case ExprKind.Like:
            case ExprKind.Glob:
            case ExprKind.Regexp:
                AppendPatternMatch(sb, e);
                break;
            case ExprKind.Raise:
                sb.Append("RAISE(").Append(e.RaiseHow.ToString().ToUpperInvariant());
                if (e.StrVal != null)
                {
                    sb.Append(", ");
                    AppendStringLiteral(sb, e.StrVal);
                }
                else if (e.Args is [{ } message])
                {
                    sb.Append(", ").Append(ExprToSql(message));
                }
                sb.Append(')');
                break;
            case ExprKind.Case:
                AppendCase(sb, e);
                break;
            default:
                throw new NotSupportedException($"Cannot serialize expression kind {e.Kind} to SQL");
        }
    }

    private static Expr? Arg(Expr e, int index)
        => e.Args != null && index < e.Args.Count ? e.Args[index] : null;

    private static void AppendInteger(StringBuilder sb, long value)
    {
        if (value >= 0)
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
        else if (value == long.MinValue)
            sb.Append("(-9223372036854775807 - 1)");
        else
            sb.Append("(-").Append((-value).ToString(CultureInfo.InvariantCulture)).Append(')');
    }

    private static void AppendReal(StringBuilder sb, double value)
    {
        if (double.IsNaN(value))
        {
            sb.Append("NULL");
            return;
        }
        if (double.IsPositiveInfinity(value))
        {
            sb.Append("1e999");
            return;
        }
        if (double.IsNegativeInfinity(value))
        {
            sb.Append("(-1e999)");
            return;
        }

        string text = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        if (text.IndexOfAny(['.', 'E', 'e']) < 0)
            text += ".0";
        if (value < 0 || (value == 0 && double.IsNegative(value)))
            sb.Append("(-").Append(text).Append(')');
        else
            sb.Append(text);
    }

    private static void AppendStringLiteral(StringBuilder sb, string value)
        => sb.Append('\'').Append(value.Replace("'", "''", StringComparison.Ordinal)).Append('\'');

    private static void AppendPatternMatch(StringBuilder sb, Expr e)
    {
        string keyword = e.Kind switch
        {
            ExprKind.Like => "LIKE",
            ExprKind.Glob => "GLOB",
            _ => "REGEXP",
        };
        sb.Append('(');
        AppendExpr(sb, Arg(e, 0));
        sb.Append(e.Negated ? " NOT " : " ").Append(keyword).Append(' ');
        AppendExpr(sb, Arg(e, 1));
        if (e.Args is { Count: > 2 })
        {
            sb.Append(" ESCAPE (");
            AppendExpr(sb, e.Args[2]);
            sb.Append(')');
        }
        sb.Append(')');
    }

    private static void AppendCase(StringBuilder sb, Expr e)
    {
        sb.Append("CASE");
        if (e.LeftExpr != null)
        {
            sb.Append(' ');
            AppendExpr(sb, e.LeftExpr);
        }
        IReadOnlyList<Expr> args = e.Args is null ? Array.Empty<Expr>() : e.Args;
        bool hasElse = args.Count % 2 == 1;
        int nPairs = hasElse ? args.Count - 1 : args.Count;
        for (int i = 0; i < nPairs; i += 2)
        {
            sb.Append(" WHEN ");
            AppendExpr(sb, args[i]);
            sb.Append(" THEN ");
            AppendExpr(sb, args[i + 1]);
        }
        if (hasElse)
        {
            sb.Append(" ELSE ");
            AppendExpr(sb, args[args.Count - 1]);
        }
        sb.Append(" END");
    }

    private static bool IsBareDateTimeKeyword(Expr e)
        => (e.Args == null || e.Args.Count == 0) && e.Over == null && e.Filter == null && !e.Distinct &&
           (SqlIdentifier.Equals(e.Name, "current_date") ||
            SqlIdentifier.Equals(e.Name, "current_time") ||
            SqlIdentifier.Equals(e.Name, "current_timestamp"));

    private static void AppendFunction(StringBuilder sb, Expr e)
    {
        if (IsBareDateTimeKeyword(e))
        {
            sb.Append(e.Name);
            return;
        }

        sb.Append(SatsaviDB.Functions.FunctionRegistry.DisplayName(e.Name ?? string.Empty)).Append('(');
        if (e.Distinct)
            sb.Append("DISTINCT ");
        if (e.Args != null)
            AppendExprList(sb, e.Args);
        sb.Append(')');

        if (e.Filter != null)
        {
            sb.Append(" FILTER (WHERE ");
            AppendExpr(sb, e.Filter);
            sb.Append(')');
        }

        if (e.Over is { IsReference: true, WindowName: { } windowName })
        {
            sb.Append(" OVER ").Append(QuoteIdentifier(windowName));
        }
        else if (e.Over != null)
        {
            sb.Append(" OVER (");
            AppendWindowSpec(sb, e.Over);
            sb.Append(')');
        }
    }

    private static void AppendWindowSpec(StringBuilder sb, WindowSpec spec)
    {
        bool needSpace = false;
        if (spec.WindowName != null)
        {
            sb.Append(QuoteIdentifier(spec.WindowName));
            needSpace = true;
        }
        if (spec.PartitionBy is { Count: > 0 })
        {
            if (needSpace) sb.Append(' ');
            sb.Append("PARTITION BY ");
            AppendExprList(sb, spec.PartitionBy);
            needSpace = true;
        }
        if (spec.OrderBy is { Count: > 0 })
        {
            if (needSpace) sb.Append(' ');
            sb.Append("ORDER BY ");
            AppendOrderByItems(sb, spec.OrderBy);
            needSpace = true;
        }
        if (spec.HasExplicitFrame)
        {
            if (needSpace) sb.Append(' ');
            sb.Append(spec.FrameType switch
            {
                WindowFrameType.Rows => "ROWS",
                WindowFrameType.Groups => "GROUPS",
                _ => "RANGE",
            });
            sb.Append(" BETWEEN ").Append(FrameBoundToSql(spec.FrameStart, spec.FrameStartOffset));
            sb.Append(" AND ").Append(FrameBoundToSql(spec.FrameEnd, spec.FrameEndOffset));
            sb.Append(spec.Exclusion switch
            {
                WindowFrameExclusion.NoOthers => " EXCLUDE NO OTHERS",
                WindowFrameExclusion.CurrentRow => " EXCLUDE CURRENT ROW",
                WindowFrameExclusion.Group => " EXCLUDE GROUP",
                WindowFrameExclusion.Ties => " EXCLUDE TIES",
                _ => "",
            });
        }
    }

    private static string FrameBoundToSql(WindowFrameBound bound, Expr? offset) => bound switch
    {
        WindowFrameBound.UnboundedPreceding => "UNBOUNDED PRECEDING",
        WindowFrameBound.Preceding => "(" + (offset != null ? ExprToSql(offset) : "1") + ") PRECEDING",
        WindowFrameBound.CurrentRow => "CURRENT ROW",
        WindowFrameBound.Following => "(" + (offset != null ? ExprToSql(offset) : "1") + ") FOLLOWING",
        WindowFrameBound.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        _ => "CURRENT ROW"
    };

    private static void AppendWith(StringBuilder sb, List<CteDefinition>? ctes)
    {
        if (ctes is not { Count: > 0 })
            return;
        sb.Append("WITH ");
        for (int i = 0; i < ctes.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            AppendCte(sb, ctes[i]);
        }
        sb.Append(' ');
    }

    private static void AppendCte(StringBuilder sb, CteDefinition cte)
    {
        sb.Append(QuoteIdentifier(cte.Name));
        if (cte.ColumnNames is { Count: > 0 })
        {
            sb.Append('(');
            AppendJoined(sb, cte.ColumnNames, QuoteIdentifier);
            sb.Append(')');
        }
        sb.Append(" AS (");
        AppendSelect(sb, cte.Body);
        sb.Append(')');
    }

    private static void AppendSelect(StringBuilder sb, Select sel)
    {
        AppendWith(sb, sel.Ctes);
        AppendCompound(sb, sel);
    }

    private static void AppendCompound(StringBuilder sb, Select sel)
    {
        if (sel.Prior != null)
        {
            AppendCompound(sb, sel.Prior);
            sb.Append(sel.CompoundOp switch
            {
                CompoundOp.UnionAll => " UNION ALL ",
                CompoundOp.Intersect => " INTERSECT ",
                CompoundOp.Except => " EXCEPT ",
                _ => " UNION ",
            });
        }
        AppendOneBranch(sb, sel);
    }

    private static void AppendOneBranch(StringBuilder sb, Select sel)
    {
        sb.Append("SELECT ");
        if (sel.Distinct) sb.Append("DISTINCT ");
        else if (sel.All) sb.Append("ALL ");
        AppendResultColumns(sb, sel.Columns);

        if (sel.From.Count > 0)
        {
            sb.Append(" FROM ");
            AppendFrom(sb, sel.From);
        }
        AppendClause(sb, " WHERE ", sel.Where);
        if (sel.GroupBy is { Count: > 0 })
        {
            sb.Append(" GROUP BY ");
            AppendExprList(sb, sel.GroupBy);
        }
        AppendClause(sb, " HAVING ", sel.Having);
        if (sel.WindowDefs is { Count: > 0 })
        {
            sb.Append(" WINDOW ");
            for (int i = 0; i < sel.WindowDefs.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(QuoteIdentifier(sel.WindowDefs[i].Name)).Append(" AS (");
                AppendWindowSpec(sb, sel.WindowDefs[i].Spec);
                sb.Append(')');
            }
        }
        AppendOrderBy(sb, sel.OrderBy);
        AppendLimit(sb, sel.Limit, sel.Offset, sel.WithTies);
    }

    private static void AppendResultColumns(StringBuilder sb, List<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            ResultColumn column = columns[i];
            if (column.IsStar && column.Expression == null)
            {
                if (column.TableStar != null)
                    sb.Append(QuoteIdentifier(column.TableStar)).Append('.');
                sb.Append('*');
            }
            else
            {
                AppendExpr(sb, column.Expression);
            }
            if (column.Alias != null)
                sb.Append(" AS ").Append(QuoteIdentifier(column.Alias));
        }
    }

    private static void AppendFrom(StringBuilder sb, List<FromItem> from)
    {
        for (int i = 0; i < from.Count; i++)
        {
            FromItem f = from[i];
            if (i > 0)
                AppendJoinOperator(sb, f.Join);
            AppendFromItem(sb, f);
        }
    }

    private static void AppendJoinOperator(StringBuilder sb, JoinType join)
    {
        if (join == JoinType.None)
        {
            sb.Append(", ");
            return;
        }
        sb.Append(' ');
        if ((join & JoinType.Natural) != 0) sb.Append("NATURAL ");
        if ((join & JoinType.Left) != 0) sb.Append("LEFT ");
        if ((join & JoinType.Right) != 0) sb.Append("RIGHT ");
        if ((join & JoinType.Full) != 0) sb.Append("FULL ");
        if ((join & JoinType.Outer) != 0) sb.Append("OUTER ");
        if ((join & JoinType.Inner) != 0) sb.Append("INNER ");
        if ((join & JoinType.Cross) != 0) sb.Append("CROSS ");
        sb.Append("JOIN ");
    }

    private static void AppendFromItem(StringBuilder sb, FromItem f)
    {
        if (f.SubSelect != null)
        {
            sb.Append('(');
            AppendSelect(sb, f.SubSelect);
            sb.Append(')');
        }
        else if (f.ValuesList != null)
        {
            sb.Append("(VALUES ");
            for (int row = 0; row < f.ValuesList.Count; row++)
            {
                if (row > 0) sb.Append(", ");
                sb.Append('(');
                AppendExprList(sb, f.ValuesList[row]);
                sb.Append(')');
            }
            sb.Append(')');
        }
        else if (f.FuncName != null)
        {
            sb.Append(QuoteIdentifier(f.FuncName)).Append('(');
            if (f.FuncArgs != null)
                AppendExprList(sb, f.FuncArgs);
            sb.Append(')');
        }
        else
        {
            AppendQualifiedName(sb, f.SchemaName, f.TableName ?? string.Empty);
        }

        if (f.Alias != null)
        {
            sb.Append(" AS ").Append(QuoteIdentifier(f.Alias));
            if (f.ValuesColumns is { Count: > 0 })
            {
                sb.Append('(');
                AppendJoined(sb, f.ValuesColumns, QuoteIdentifier);
                sb.Append(')');
            }
        }

        if (f.JoinOn != null)
        {
            sb.Append(" ON ");
            AppendExpr(sb, f.JoinOn);
        }
        else if (f.JoinUsing is { Count: > 0 })
        {
            sb.Append(" USING (");
            AppendJoined(sb, f.JoinUsing, QuoteIdentifier);
            sb.Append(')');
        }
    }

    private static void AppendOrderBy(StringBuilder sb, List<OrderByItem>? orderBy)
    {
        if (orderBy is not { Count: > 0 })
            return;
        sb.Append(" ORDER BY ");
        AppendOrderByItems(sb, orderBy);
    }

    private static void AppendOrderByItems(StringBuilder sb, List<OrderByItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            AppendExpr(sb, items[i].Expr);
            if (items[i].Desc) sb.Append(" DESC");
            if (items[i].NullsFirst) sb.Append(" NULLS FIRST");
            if (items[i].NullsLast) sb.Append(" NULLS LAST");
        }
    }

    private static void AppendLimit(StringBuilder sb, Expr? limit, Expr? offset, bool withTies)
    {
        if (limit == null)
            return;
        sb.Append(" LIMIT ");
        AppendExpr(sb, limit);
        if (offset != null)
        {
            sb.Append(" OFFSET ");
            AppendExpr(sb, offset);
        }
        if (withTies)
            sb.Append(" WITH TIES");
    }

    private static void AppendClause(StringBuilder sb, string keyword, Expr? expr)
    {
        if (expr == null)
            return;
        sb.Append(keyword);
        AppendExpr(sb, expr);
    }

    private static void AppendExprList(StringBuilder sb, List<Expr> exprs)
    {
        for (int i = 0; i < exprs.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            AppendExpr(sb, exprs[i]);
        }
    }

    private static void AppendJoined(StringBuilder sb, List<string> items, Func<string, string> selector)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(selector(items[i]));
        }
    }
}
