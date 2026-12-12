namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private List<string>? _runningTriggerPrograms;

    internal int TriggerProgramDepth => _runningTriggerPrograms?.Count ?? 0;

    internal bool IsTriggerProgramRunning(string programKey)
    {
        if (_runningTriggerPrograms == null)
            return false;
        for (int i = 0; i < _runningTriggerPrograms.Count; i++)
        {
            if (string.Equals(_runningTriggerPrograms[i], programKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal void PushTriggerProgram(string programKey)
        => (_runningTriggerPrograms ??= new List<string>()).Add(programKey);

    internal void PopTriggerProgram()
        => _runningTriggerPrograms!.RemoveAt(_runningTriggerPrograms.Count - 1);
}
