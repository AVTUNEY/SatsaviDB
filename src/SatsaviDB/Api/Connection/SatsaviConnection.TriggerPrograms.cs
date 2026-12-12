using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private List<string>? _runningTriggerPrograms;
    private int _nestedStatementDepth;
    private bool _rowIgnoreRequested;

    internal bool IsRunningNestedStatement => _nestedStatementDepth > 0;

    internal int PendingConstraintAction { get; set; }

    internal void EnterNestedStatement() => _nestedStatementDepth++;

    internal void LeaveNestedStatement() => _nestedStatementDepth--;

    internal void RequestRowIgnore() => _rowIgnoreRequested = true;

    internal bool TakeRowIgnoreRequest()
    {
        bool requested = _rowIgnoreRequested;
        _rowIgnoreRequested = false;
        return requested;
    }

    internal int TriggerProgramDepth => _runningTriggerPrograms?.Count ?? 0;

    internal bool IsTriggerProgramRunning(string programKey)
    {
        if (_runningTriggerPrograms == null)
            return false;
        for (int i = 0; i < _runningTriggerPrograms.Count; i++)
        {
            if (SqlIdentifier.Equals(_runningTriggerPrograms[i], programKey))
                return true;
        }

        return false;
    }

    internal void PushTriggerProgram(string programKey)
        => (_runningTriggerPrograms ??= new List<string>()).Add(programKey);

    internal void PopTriggerProgram()
        => _runningTriggerPrograms!.RemoveAt(_runningTriggerPrograms.Count - 1);
}
