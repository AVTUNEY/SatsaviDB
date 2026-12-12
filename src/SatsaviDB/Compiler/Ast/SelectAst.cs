using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum WindowFrameType { Rows, Range, Groups }

internal enum WindowFrameBound
{
    UnboundedPreceding,
    Preceding,
    CurrentRow,
    Following,
    UnboundedFollowing,
}

internal enum WindowFrameExclusion { None, NoOthers, CurrentRow, Group, Ties }

internal class WindowSpec
{
    public bool IsReference;
    public bool HasExplicitFrame;
    public string? WindowName;
    public List<Expr>? PartitionBy;
    public List<OrderByItem>? OrderBy;
    public WindowFrameType FrameType = WindowFrameType.Range;
    public WindowFrameBound FrameStart = WindowFrameBound.UnboundedPreceding;
    public Expr? FrameStartOffset;
    public WindowFrameBound FrameEnd = WindowFrameBound.CurrentRow;
    public Expr? FrameEndOffset;
    public WindowFrameExclusion Exclusion;

    internal WindowSpec ShallowCopy() => (WindowSpec)MemberwiseClone();
}

internal class ResultColumn
{
    public Expr? Expression;
    public string? Alias;
    public bool IsStar;
    public string? TableStar;
    public string? SourceName;

    internal ResultColumn ShallowCopy() => (ResultColumn)MemberwiseClone();
}

internal class FromItem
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
    public string? IndexedBy;
    public List<FromItem>? JoinedItems;

    internal FromItem ShallowCopy() => (FromItem)MemberwiseClone();
}

[System.Flags]
internal enum JoinType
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

internal class OrderByItem
{
    public Expr Expr = null!;
    public bool Desc;
    public bool NullsFirst;
    public bool NullsLast;

    public bool ReversesNulls => Desc ? NullsFirst : NullsLast;

    internal OrderByItem ShallowCopy() => (OrderByItem)MemberwiseClone();
}

internal class Select : Statement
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

    internal Select ShallowCopy() => (Select)MemberwiseClone();
}

internal enum CompoundOp { None, Union, UnionAll, Intersect, Except }

internal class CteDefinition
{
    public string Name = "";
    public List<string>? ColumnNames;
    public Select Body = null!;

    internal CteDefinition ShallowCopy() => (CteDefinition)MemberwiseClone();
}
