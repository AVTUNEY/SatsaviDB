namespace SatsaviDB.Compiler;

public abstract class Statement
{
    public string? OriginalSql;
}

public enum ConflictClause { None, Rollback, Abort, Fail, Ignore, Replace }

public class ExplainStmt : Statement
{
    public Statement Inner = null!;
    public bool QueryPlan;
}
