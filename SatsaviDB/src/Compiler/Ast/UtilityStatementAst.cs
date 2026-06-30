using System.Collections.Generic;

namespace SatsaviDB.Compiler;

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
