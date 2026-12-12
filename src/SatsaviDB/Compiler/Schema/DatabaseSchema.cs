namespace SatsaviDB.Compiler;

internal class DatabaseSchema
{
    private readonly Dictionary<string, TableInfo> _tables =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IndexInfo> _indexes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerInfo> _triggers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, List<IndexInfo>> _indexesByTable =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<TriggerInfo>> _triggersByTable =
        new(StringComparer.OrdinalIgnoreCase);

    public int SchemaVersion { get; private set; }
    public bool ForeignKeysEnabled { get; set; }
    public int StatisticsVersion { get; private set; }

    public SatsaviDB.Execution.Mem[]? TriggerNewRow { get; set; }
    public SatsaviDB.Execution.Mem[]? TriggerOldRow { get; set; }
    public TableInfo? TriggerTableInfo { get; set; }

    public TableInfo? FindTable(string name, string schema = "main")
    {
        if (IsMainSchema(schema))
            return _tables.TryGetValue(name, out var table) ? table : null;
        return _tables.TryGetValue($"{schema}.{name}", out var attached) ? attached : null;
    }

    private static bool IsMainSchema(string? schema)
        => string.IsNullOrEmpty(schema) || string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase);

    public TableInfo? FindTableInSchema(string name, string schemaName)
    {
        bool isMain = string.Equals(schemaName, "main", StringComparison.OrdinalIgnoreCase);
        string key = isMain ? name : $"{schemaName}.{name}";
        return _tables.TryGetValue(key, out var table) &&
               string.Equals(table.Schema, schemaName, StringComparison.OrdinalIgnoreCase)
            ? table
            : null;
    }

    public void AddTable(TableInfo t) { _tables[t.Name] = t; SchemaVersion++; }

    public void RemoveTable(string name, string schema = "main")
    { _tables.Remove(name); SchemaVersion++; }

    public IEnumerable<TableInfo> Tables => _tables.Values;
    public IEnumerable<TableInfo> AllTables() => _tables.Values;
    public bool HasTriggers => _triggers.Count != 0;

    internal void MarkFtsTablesStale()
    {
        foreach (var table in _tables.Values)
        {
            if (table.IsFts5)
                table.FtsIndexStale = true;
        }
    }

    internal void MarkStorageRebased()
    {
        foreach (var table in _tables.Values)
            table.InvalidateColumnCache();
        SchemaVersion++;
        StatisticsVersion++;
    }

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

    public void AddIndex(IndexInfo idx)
    {
        _indexes[idx.Name] = idx;
        if (!_indexesByTable.TryGetValue(idx.TableName, out var list))
            _indexesByTable[idx.TableName] = list = new List<IndexInfo>();
        list.Add(idx);
    }

    public IndexInfo? FindIndex(string name)
        => _indexes.TryGetValue(name, out var idx) ? idx : null;

    public IEnumerable<IndexInfo> AllIndexes() => _indexes.Values;

    internal void ResetMainSchema()
    {
        var mainTables = _tables.Values
            .Where(static table => string.Equals(table.Schema, "main",
                StringComparison.OrdinalIgnoreCase))
            .Select(static table => table.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string indexName in _indexes.Values
            .Where(index => mainTables.Contains(index.TableName))
            .Select(static index => index.Name).ToArray())
            DropIndex(indexName);
        foreach (string triggerName in _triggers.Values
            .Where(trigger => mainTables.Contains(trigger.Table))
            .Select(static trigger => trigger.Name).ToArray())
            DropTrigger(triggerName);
        foreach (string key in _tables
            .Where(pair => string.Equals(pair.Value.Schema, "main",
                StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.Key).ToArray())
            _tables.Remove(key);
        SchemaVersion++;
        StatisticsVersion++;
    }

    public void DropIndex(string name)
    {
        if (_indexes.TryGetValue(name, out var idx))
        {
            _indexes.Remove(name);
            if (_indexesByTable.TryGetValue(idx.TableName, out var list))
                list.Remove(idx);
        }
    }

    public IReadOnlyList<IndexInfo> IndexesForTable(string tableName)
        => _indexesByTable.TryGetValue(tableName, out var list)
            ? list
            : Array.Empty<IndexInfo>();

    public void RefreshStatistics()
    {
        foreach (var idx in _indexes.Values)
        {
            idx.AllowExactKeyCacheRebuild();
            RefreshIndexStatistics(idx);
        }
        StatisticsVersion++;
    }

    internal void MarkStatisticsLoaded() => StatisticsVersion++;

    private static void RefreshIndexStatistics(IndexInfo idx)
    {
        int keyColumns = idx.Columns.Count;
        var stats = new IndexStatistics
        {
            RowCount = idx.Entries.Count,
            DistinctPrefixCounts = keyColumns == 0 ? Array.Empty<long>() : new long[keyColumns]
        };

        if (idx.Entries.Count == 0 || keyColumns == 0)
        {
            idx.Statistics = stats;
            return;
        }

        for (int prefix = 1; prefix <= keyColumns; prefix++)
        {
            long distinct = 1;
            var previous = idx.Entries[0].Keys;
            for (int i = 1; i < idx.Entries.Count; i++)
            {
                var current = idx.Entries[i].Keys;
                if (IndexInfo.CompareKeys(previous, current, prefix) != 0)
                {
                    distinct++;
                    previous = current;
                }
            }
            stats.DistinctPrefixCounts[prefix - 1] = distinct;
        }

        idx.Statistics = stats;
    }

    public void AddTrigger(TriggerInfo trig)
    {
        _triggers[trig.Name] = trig;
        if (!_triggersByTable.TryGetValue(trig.Table, out var list))
            _triggersByTable[trig.Table] = list = new List<TriggerInfo>();
        list.Add(trig);
    }

    public bool TriggerExists(string name, string schema = "main")
        => _triggers.ContainsKey(name);

    public TriggerInfo? FindTrigger(string name)
        => _triggers.TryGetValue(name, out var trigger) ? trigger : null;

    public IEnumerable<TriggerInfo> AllTriggers() => _triggers.Values;

    public IReadOnlyList<TriggerInfo> TriggersOnTable(string table)
        => _triggersByTable.TryGetValue(table, out var list)
            ? list.ToArray()
            : Array.Empty<TriggerInfo>();

    internal void RenameTable(TableInfo table, string newName)
    {
        string oldName = table.Name;
        _tables.Remove(oldName);
        table.Name = newName;
        _tables[newName] = table;
        if (_indexesByTable.Remove(oldName, out var indexes))
        {
            foreach (var index in indexes)
                index.TableName = newName;
            _indexesByTable[newName] = indexes;
        }

        if (_triggersByTable.Remove(oldName, out var triggers))
        {
            foreach (var trigger in triggers)
                trigger.Table = newName;
            _triggersByTable[newName] = triggers;
        }

        SchemaVersion++;
    }

    internal void ReplaceTable(TableInfo current, TableInfo replacement)
    {
        if (_tables.TryGetValue(current.Name, out var existing) && ReferenceEquals(existing, current))
            _tables[current.Name] = replacement;
        SchemaVersion++;
    }

    internal void ReplaceTrigger(TriggerInfo current, TriggerInfo replacement)
    {
        DropTrigger(current.Name);
        AddTrigger(replacement);
    }

    public void DropTrigger(string name, string schema = "main")
    {
        if (_triggers.TryGetValue(name, out var trig))
        {
            _triggers.Remove(name);
            if (_triggersByTable.TryGetValue(trig.Table, out var list))
                list.Remove(trig);
        }
    }

    public IEnumerable<TriggerInfo> TriggersForTable(string table, TriggerEvent evt, TriggerTiming timing,
        IReadOnlyList<string>? updatedCols = null)
    {
        if (!_triggersByTable.TryGetValue(table, out var candidates))
            yield break;

        HashSet<string>? updatedColSet = null;
        foreach (var tr in candidates)
        {
            if (tr.Event != evt || tr.Timing != timing) continue;
            if (evt == TriggerEvent.Update && tr.UpdateCols != null && tr.UpdateCols.Count > 0
                && updatedCols != null && updatedCols.Count > 0)
            {
                if (updatedColSet == null)
                {
                    updatedColSet = new HashSet<string>(updatedCols.Count, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < updatedCols.Count; i++)
                        updatedColSet.Add(updatedCols[i]);
                }
                bool found = false;
                for (int i = 0; i < tr.UpdateCols.Count; i++)
                    if (updatedColSet.Contains(tr.UpdateCols[i])) { found = true; break; }
                if (!found) continue;
            }
            yield return tr;
        }
    }

    internal bool HasTriggerForTable(string table, TriggerEvent evt, TriggerTiming? timing = null)
    {
        if (!_triggersByTable.TryGetValue(table, out var candidates))
            return false;

        for (int i = 0; i < candidates.Count; i++)
        {
            TriggerInfo trigger = candidates[i];
            if (trigger.Event == evt && (!timing.HasValue || trigger.Timing == timing.Value))
                return true;
        }

        return false;
    }
}
