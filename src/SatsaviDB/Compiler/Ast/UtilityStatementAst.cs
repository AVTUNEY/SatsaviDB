using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal class BeginStmt : Statement { public TransactionMode Mode; }
internal class CommitStmt : Statement { }
internal class RollbackStmt : Statement { public string? Savepoint; }
internal class SavepointStmt : Statement { public string Name = ""; }
internal class ReleaseStmt : Statement { public string Name = ""; }

internal enum TransactionMode { Deferred, Immediate, Exclusive }

internal class PragmaStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public Expr? Value;
    public bool IsCall;
}

internal enum TriggerTiming { Before, After, InsteadOf }
internal enum TriggerEvent { Insert, Update, Delete }

internal class CreateTriggerStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Temp;
    public TriggerTiming Timing;
    public TriggerEvent Event;
    public List<string>? UpdateCols;
    public string Table = "";
    public string? TableSchema;
    public List<Statement> Body = new();
    public Expr? When;
}

internal class DropTriggerStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfExists;
}

internal class AttachStmt : Statement
{
    public Expr FileName = null!;
    public string SchemaName = "";
}

internal class DetachStmt : Statement
{
    public string SchemaName = "";
}

internal class VacuumStmt : Statement
{
    public string? Schema;
    public Expr? IntoFile;
}

internal class AnalyzeStmt : Statement
{
    public string? Schema;
    public string? Target;
}

internal class ReindexStmt : Statement
{
    public string? Schema;
    public string? Target;
}
