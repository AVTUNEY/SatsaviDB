using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum ExprKind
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
    Row,
}

internal class Expr
{
    public ExprKind Kind;
    public string? Name;
    public string? TableName;
    public string? SchemaName;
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
    public bool DoubleQuoted;
    internal int Position;
    public Execution.Affinity ComparisonAffinity;
    public Execution.Affinity OuterAffinity;
    public string? OuterCollation;

    internal Expr ShallowCopy() => (Expr)MemberwiseClone();

    internal void ReplaceWith(Expr source)
    {
        Kind = source.Kind;
        Name = source.Name;
        TableName = source.TableName;
        SchemaName = source.SchemaName;
        IntVal = source.IntVal;
        FloatVal = source.FloatVal;
        StrVal = source.StrVal;
        Args = source.Args;
        SubSelect = source.SubSelect;
        CastType = source.CastType;
        Negated = source.Negated;
        Distinct = source.Distinct;
        Collation = source.Collation;
        VarNumber = source.VarNumber;
        VarName = source.VarName;
        Over = source.Over;
        Filter = source.Filter;
        RaiseHow = source.RaiseHow;
        LeftExpr = source.LeftExpr;
        Alias = source.Alias;
        DoubleQuoted = source.DoubleQuoted;
        ComparisonAffinity = source.ComparisonAffinity;
        OuterAffinity = source.OuterAffinity;
        OuterCollation = source.OuterCollation;
    }
}

internal sealed class FunctionCallExpr : Expr
{
    public string? Spelling;
}

internal enum RaiseType { Abort, Fail, Ignore, Rollback }
