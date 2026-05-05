namespace SatsaviDB.Compiler;

public class DatabaseSchema
{
    private readonly Dictionary<string, TableInfo> _tables =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IndexInfo> _indexes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerInfo> _triggers =
        new(StringComparer.OrdinalIgnoreCase);

    public int SchemaVersion { get; private set; }

    public SatsaviDB.Vdbe.Mem[]? TriggerNewRow { get; set; }
    public SatsaviDB.Vdbe.Mem[]? TriggerOldRow { get; set; }
    public TableInfo? TriggerTableInfo { get; set; }

    public TableInfo? FindTable(string name, string schema = "main")
    {
        if (_tables.TryGetValue(name, out var t)) return t;
        if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
            if (_tables.TryGetValue($"{schema}.{name}", out var t2)) return t2;
        return null;
    }

    public void AddTable(TableInfo t) { _tables[t.Name] = t; SchemaVersion++; }

    public void RemoveTable(string name, string schema = "main")
    { _tables.Remove(name); SchemaVersion++; }

    public IEnumerable<TableInfo> Tables => _tables.Values;
    public IEnumerable<TableInfo> AllTables() => _tables.Values;

    public void AddTableWithSchema(TableInfo t, string schemaName)
    {
        t.Schema = schemaName;
        _tables[$"{schemaName}.{t.Name}"] = t;
        SchemaVersion++;
    }

    public void RemoveSchemaPrefix(string schemaName)
    {
        string prefix = schemaName + ".";
        var keys = new List<string>();
        foreach (var k in _tables.Keys)
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) keys.Add(k);
        foreach (var k in keys) _tables.Remove(k);
        if (keys.Count > 0) SchemaVersion++;
    }

    public void AddIndex(IndexInfo idx) => _indexes[idx.Name] = idx;

    public IndexInfo? FindIndex(string name)
        => _indexes.TryGetValue(name, out var idx) ? idx : null;

    public void DropIndex(string name) => _indexes.Remove(name);

    public IEnumerable<IndexInfo> IndexesForTable(string tableName)
    {
        foreach (var idx in _indexes.Values)
            if (string.Equals(idx.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                yield return idx;
    }

    public void AddTrigger(TriggerInfo trig) => _triggers[trig.Name] = trig;

    public bool TriggerExists(string name, string schema = "main")
        => _triggers.ContainsKey(name);

    public void DropTrigger(string name, string schema = "main")
        => _triggers.Remove(name);

    public IEnumerable<TriggerInfo> TriggersForTable(string table, TriggerEvent evt, TriggerTiming timing,
        IEnumerable<string>? updatedCols = null)
    {
        var updatedColSet = updatedCols != null
            ? new System.Collections.Generic.HashSet<string>(updatedCols, StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var tr in _triggers.Values)
        {
            if (!string.Equals(tr.Table, table, StringComparison.OrdinalIgnoreCase)) continue;
            if (tr.Event != evt || tr.Timing != timing) continue;
            if (evt == TriggerEvent.Update && tr.UpdateCols != null && tr.UpdateCols.Count > 0
                && updatedColSet != null
                && !tr.UpdateCols.Any(c => updatedColSet.Contains(c)))
                continue;
            yield return tr;
        }
    }
}
