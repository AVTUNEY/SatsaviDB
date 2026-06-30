using System.Collections.Generic;

namespace SatsaviDB.Compiler;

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

public class CteDefinition
{
    public string Name = "";
    public List<string>? ColumnNames;
    public Select Body = null!;
}
