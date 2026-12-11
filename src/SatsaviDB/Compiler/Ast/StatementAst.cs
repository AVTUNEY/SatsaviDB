namespace SatsaviDB.Compiler;

internal abstract class Statement
{
    public string? OriginalSql;
    public int VariableCount;
}

internal enum ConflictClause { None, Rollback, Abort, Fail, Ignore, Replace }

internal class ExplainStmt : Statement
{
    public Statement Inner = null!;
    public bool QueryPlan;
}
