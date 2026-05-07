using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public abstract class Statement
{

    public string? OriginalSql;
}

public enum ExprKind
{
    Lit_Int, Lit_Float, Lit_String, Lit_Blob, Lit_Null,
    Column, Star,
    Unary,
    Binary,
    Between,
    In_List, In_Select,
    Like, Glob, Regexp,
    Case,
    Cast,
    Function,
    Subquery,
    Exists,
    IsNull, IsNotNull,
    Variable,
    Rowid,
    Raise,
}

public class Expr
{
    public ExprKind Kind;
    public string? Name;
    public string? TableName;
    public long IntVal;
    public double FloatVal;
    public string? StrVal;
    public List<Expr>? Args;
    public Select? SubSelect;
    public string? CastType;
    public bool Negated;
    public bool Distinct;
    public string? Collation;
    public int VarNumber;
    public string? VarName;
    public WindowSpec? Over;
    public Expr? Filter;
    public RaiseType RaiseHow;
    public Expr? LeftExpr;
    public string? Alias;
}

public enum RaiseType { Abort, Fail, Ignore, Rollback }

public enum WindowFrameType { Rows, Range, Groups }

public enum WindowFrameBound
{
    UnboundedPreceding,
    Preceding,
    CurrentRow,
    Following,
    UnboundedFollowing,
}

public class WindowSpec
{
    public string? WindowName;
    public List<Expr>? PartitionBy;
    public List<OrderByItem>? OrderBy;
    public WindowFrameType FrameType = WindowFrameType.Range;
    public WindowFrameBound FrameStart = WindowFrameBound.UnboundedPreceding;
    public Expr? FrameStartOffset;
    public WindowFrameBound FrameEnd = WindowFrameBound.CurrentRow;
    public Expr? FrameEndOffset;
}

public class ResultColumn
{
    public Expr? Expression;
    public string? Alias;
    public bool IsStar;
    public string? TableStar;
}

public class FromItem
{
    public string? TableName;
    public string? SchemaName;
    public string? Alias;
    public Select? SubSelect;
    public List<List<Expr>>? ValuesList;
    public List<string>? ValuesColumns;
    public JoinType Join;
    public Expr? JoinOn;
    public List<string>? JoinUsing;
    public string? FuncName;
    public List<Expr>? FuncArgs;
}

[System.Flags]
public enum JoinType
{
    None = 0,
    Inner = 1,
    Left = 2,
    Right = 4,
    Cross = 8,
    Natural = 16,
    Outer = 32,
    Full = 64,
}

public class OrderByItem
{
    public Expr Expr = null!;
    public bool Desc;
    public bool NullsLast;
}

public class Select : Statement
{
    public bool Distinct;
    public bool All;
    public List<ResultColumn> Columns = new();
    public List<FromItem> From = new();
    public Expr? Where;
    public List<Expr>? GroupBy;
    public Expr? Having;
    public List<OrderByItem>? OrderBy;
    public Expr? Limit;
    public Expr? Offset;
    public bool WithTies;

    public CompoundOp CompoundOp;
    public Select? Prior;
    public List<CteDefinition>? Ctes;
    public List<(string Name, WindowSpec Spec)>? WindowDefs;
}

public enum CompoundOp { None, Union, UnionAll, Intersect, Except }

public class InsertStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public List<string>? Columns;
    public Select? SelectSource;
    public List<List<Expr>>? Values;
    public bool DefaultValues;
    public ConflictClause OnConflict;

    public List<string>? UpsertConflictCols;
    public Expr? UpsertConflictWhere;
    public List<(string Col, Expr Val)>? UpsertSetClauses;
    public Expr? UpsertDoUpdateWhere;
    public bool UpsertDoNothing;

    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

public class UpdateStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public string? Alias;
    public List<(string Col, Expr Val)> Sets = new();
    public List<FromItem>? From;
    public Expr? Where;
    public List<OrderByItem>? OrderBy;
    public Expr? Limit;
    public Expr? Offset;
    public ConflictClause OnConflict;
    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

public class DeleteStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public Expr? Where;
    public List<OrderByItem>? OrderBy;
    public Expr? Limit;
    public Expr? Offset;
    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

public enum ConflictClause { None, Rollback, Abort, Fail, Ignore, Replace }

public enum FkAction { NoAction, Cascade, SetNull, SetDefault, Restrict }

public class ColumnDef
{
    public string Name = "";
    public string? TypeName;
    public bool NotNull;
    public bool PrimaryKey;
    public bool Autoincrement;
    public bool Unique;
    public Expr? DefaultExpr;
    public string? Collation;
    public ConflictClause PkConflict;
    public Expr? CheckExpr;
    public string? FkTable;
    public string? FkColumn;
    public FkAction FkOnDelete;
    public FkAction FkOnUpdate;
    public bool FkDeferrable;
    public bool FkInitiallyDeferred;
    public Expr? GeneratedExpr;
    public bool IsStored;
    public bool IsGenerated;
}

public class TableConstraint
{
    public enum Kind { PrimaryKey, Unique, Check, ForeignKey }
    public Kind Type;
    public List<string> Columns = new();
    public Expr? CheckExpr;
    public string? FkTable;
    public List<string>? FkColumns;
    public FkAction FkOnDelete;
    public FkAction FkOnUpdate;
    public bool FkDeferrable;
    public bool FkInitiallyDeferred;
}

public class CreateTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Temp;
    public bool IsView;
    public bool WithoutRowId;
    public bool Strict;
    public List<ColumnDef> Columns = new();
    public List<TableConstraint> Constraints = new();
    public Select? AsSelect;
}

public class DropTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public bool IfExists;
    public bool IsView;
}

public class CreateIndexStmt : Statement
{
    public string Index = "";
    public string Table = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Unique;
    public List<IndexedColumn> Columns = new();
    public Expr? Where;
}

public class IndexedColumn
{
    public Expr Expr = null!;
    public string? Collation;
    public bool Desc;
}

public class DropIndexStmt : Statement
{
    public string Index = "";
    public string? Schema;
    public bool IfExists;
}

public class BeginStmt : Statement { public TransactionMode Mode; }
public class CommitStmt : Statement { }
public class RollbackStmt : Statement { public string? Savepoint; }
public class SavepointStmt : Statement { public string Name = ""; }
public class ReleaseStmt : Statement { public string Name = ""; }

public enum TransactionMode { Deferred, Immediate, Exclusive }

public class PragmaStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public Expr? Value;
    public bool IsCall;
}

public class ExplainStmt : Statement
{
    public Statement Inner = null!;
    public bool QueryPlan;
}

public class CteDefinition
{
    public string Name = "";
    public List<string>? ColumnNames;
    public Select Body = null!;
}

public enum AlterAction { Rename, RenameColumn, AddColumn, DropColumn, DropConstraint, AlterColumnDropNotNull, AlterColumnSetNotNull, AddConstraintCheck }

public class AlterTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public AlterAction Action;
    public string? NewTableName;
    public string? OldColumnName;
    public string? NewColumnName;
    public ColumnDef? NewColumn;
    public string? DropColumnName;
    public string? ConstraintName;
    public string? AlterColumnName;
    public Expr? AddCheckExpr;
}

public enum TriggerTiming { Before, After, InsteadOf }
public enum TriggerEvent { Insert, Update, Delete }

public class CreateTriggerStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfNotExists;
    public TriggerTiming Timing;
    public TriggerEvent Event;
    public List<string>? UpdateCols;
    public string Table = "";
    public List<Statement> Body = new();
    public Expr? When;
}

public class DropTriggerStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfExists;
}

public class AttachStmt : Statement
{
    public Expr FileName = null!;
    public string SchemaName = "";
}

public class DetachStmt : Statement
{
    public string SchemaName = "";
}

public class VacuumStmt : Statement
{
    public string? Schema;
    public Expr? IntoFile;
}

public class AnalyzeStmt : Statement
{
    public string? Schema;
    public string? Target;
}

public class ReindexStmt : Statement
{
    public string? Schema;
    public string? Target;
}

public class CreateVirtualTableStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfNotExists;
    public string ModuleName = "";
    public List<string> ModuleArgs = new();
}

public static class StatementSerializer
{
    public static string ToSql(Statement stmt) => stmt switch
    {
        InsertStmt ins => InsertToSql(ins),
        UpdateStmt upd => UpdateToSql(upd),
        DeleteStmt del => DeleteToSql(del),
        Select sel => SelectToSql(sel),
        _ => throw new System.NotSupportedException($"Cannot serialize {stmt.GetType().Name} to SQL")
    };

    private static string InsertToSql(InsertStmt ins)
    {
        var sb = new System.Text.StringBuilder("INSERT");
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
        var sb = new System.Text.StringBuilder($"UPDATE {Q(upd.Table)} SET ");
        AppendJoined(sb, upd.Sets, s => $"{s.Col} = {ExprToSql(s.Val)}");
        if (upd.Where != null) sb.Append($" WHERE {ExprToSql(upd.Where)}");
        return sb.ToString();
    }

    private static string DeleteToSql(DeleteStmt del)
    {
        var sb = new System.Text.StringBuilder($"DELETE FROM {Q(del.Table)}");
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
        var sb = new System.Text.StringBuilder("(").Append(ExprToSql(e.Args?[0])).Append(" IN (");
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
        var sb = new System.Text.StringBuilder("CASE");
        if (e.LeftExpr != null) sb.Append(' ').Append(ExprToSql(e.LeftExpr));
        var args = e.Args ?? new System.Collections.Generic.List<Expr>();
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
        var sb = new System.Text.StringBuilder();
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
        var sb = new System.Text.StringBuilder();
        AppendSelectBranch(sb, sel);
        return sb.ToString();
    }

    public static string SelectBranchToSql(Select sel)
    {
        var sb = new System.Text.StringBuilder();
        AppendOneBranch(sb, sel);
        return sb.ToString();
    }

    private static void AppendSelectBranch(System.Text.StringBuilder sb, Select sel)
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

    private static void AppendOneBranch(System.Text.StringBuilder sb, Select sel)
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

    private static void AppendJoined<T>(System.Text.StringBuilder sb, List<T> list, Func<T, string> selector)
    {
        for (int _j = 0; _j < list.Count; _j++)
        {
            if (_j > 0) sb.Append(", ");
            sb.Append(selector(list[_j]));
        }
    }
}

