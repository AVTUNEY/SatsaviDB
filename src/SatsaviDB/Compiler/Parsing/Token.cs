namespace SatsaviDB.Compiler;

internal enum TokenType
{
    Integer, Float, String, Blob, Null,
    Id,
    Select, From, Where, Order, By, Group, Having, Limit, Offset, Distinct, All,
    As, On, Using, Join, Left, Right, Inner, Cross, Natural, Outer,
    Insert, Into, Values, Default,
    Update, Set,
    Delete,
    Create, Table, Temp, Temporary, View, Index, Unique, If, Not, Exists, Drop,
    Begin, Commit, Rollback, Transaction, Deferred, Immediate, Exclusive,
    Savepoint, Release,
    Pragma, Attach, Detach,
    Primary, Key, Foreign, References, Check, Constraint,
    Autoincrement,
    NotNull2,
    Collate,
    Default2,
    Asc, Desc, Nulls, First, Last2,
    Case, When, Then, Else, End,
    In, Like, Glob, Regexp, Between, Is, Isnull, Notnull,
    And, Or, Cast, Raise, Abort, Fail, Ignore, Replace, Rollback2,
    Explain, Analyze, Reindex, Vacuum, Attach2, Detach2,
    With, Recursive, Alter,
    Returning, Do, Filter, Full,
    Over, Partition, Window, Rows, Range, Unbounded, Preceding, Following, Groups, Current, Exclude,
    Generated, Always, Stored, Virtual2,
    Trigger, Before, After, Instead, Of, For, Each, Row2,
    Union, Intersect, Except,
    Action, Cascade, Restrict, Initially, Deferrable,
    No, Nothing, Conflict,
    Add, Column, Rename, To, Database,
    Escape, Indexed, Match,
    Without, Materialized,
    Others, Ties, Within,
    Plan, Query,
    Strict,
    CurrentDate, CurrentTime, CurrentTimestamp,
    True2, False2,
    Star, Plus, Minus, Slash, Percent, Ampersand, Pipe, Tilde, Caret,
    PipePipe,
    Eq,
    Ne,
    Lt, Le, Gt, Ge,
    EqEq,
    LtGt,
    LShift, RShift,
    Arrow,
    ArrowArrow,
    LParen, RParen, Comma, Dot, Semi, Colon,
    Variable,
    Eof, Illegal,
}

internal struct Token
{
    public TokenType Type;
    public string Value;
    public int Pos;

    public Token(TokenType type, string value, int pos)
    {
        Type = type;
        Value = value;
        Pos = pos;
    }

    public override string ToString() => $"{Type}({Value}) @{Pos}";
}

