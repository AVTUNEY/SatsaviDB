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
    public Execution.Affinity ComparisonAffinity;
}

internal sealed class FunctionCallExpr : Expr
{
    public string? Spelling;
}

internal enum RaiseType { Abort, Fail, Ignore, Rollback }
