using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal class DatabaseSchema
{
    private readonly Dictionary<string, TableInfo> _tables =
        new(SqlIdentifier.Comparer);
    private readonly Dictionary<string, IndexInfo> _indexes =
        new(SqlIdentifier.Comparer);
    private readonly Dictionary<string, TriggerInfo> _triggers =
        new(SqlIdentifier.Comparer);

    private readonly Dictionary<string, List<IndexInfo>> _indexesByTable =
        new(SqlIdentifier.Comparer);
    private readonly Dictionary<string, List<TriggerInfo>> _triggersByTable =
        new(SqlIdentifier.Comparer);
    private IndexKeyOrder _mainIndexKeyOrder = IndexKeyOrder.Legacy;

    public int SchemaVersion { get; private set; }
    public bool ForeignKeysEnabled { get; set; }
    public bool RecursiveTriggers { get; set; }
    public bool WritableSchema { get; set; }
    public int StatisticsVersion { get; private set; }

    public SatsaviDB.Execution.Mem[]? TriggerNewRow { get; set; }
    public SatsaviDB.Execution.Mem[]? TriggerOldRow { get; set; }
    public TableInfo? TriggerTableInfo { get; set; }

    public static string QualifiedKey(string? schema, string name)
        => IsMainSchema(schema) ? name : schema + "." + name;

    public static bool IsMainSchema(string? schema)
        => string.IsNullOrEmpty(schema) || SqlIdentifier.Equals(schema, "main");

    public static string KeyOf(TableInfo table) => QualifiedKey(table.Schema, table.Name);

    private sealed class DatabaseList
    {
        public string MainFile = "";
        public readonly List<string> Names = new();
        public readonly List<string> Files = new();
        public Dictionary<string, IndexKeyOrder>? IndexKeyOrders;
    }

    private DatabaseList? _databases;

    public IReadOnlyList<string> AttachedSchemaNames => (IReadOnlyList<string>?)_databases?.Names ?? Array.Empty<string>();

    public IReadOnlyList<string> AttachedSchemaFiles => (IReadOnlyList<string>?)_databases?.Files ?? Array.Empty<string>();

    public string MainFile
    {
        get => _databases?.MainFile ?? "";
        internal set
        {
            if (value.Length > 0 || _databases != null)
                (_databases ??= new DatabaseList()).MainFile = value;
        }
    }

    internal void RegisterSchema(string schemaName, string file = "")
    {
        if (HasSchema(schemaName))
            return;
        _databases ??= new DatabaseList();
        _databases.Names.Add(schemaName);
        _databases.Files.Add(file);
    }

    internal void UnregisterSchema(string schemaName)
    {
        RemoveSchema(schemaName);
        if (_databases == null)
            return;
        for (int i = _databases.Names.Count - 1; i >= 0; i--)
        {
            if (!SqlIdentifier.Equals(_databases.Names[i], schemaName))
                continue;
            _databases.Names.RemoveAt(i);
            _databases.Files.RemoveAt(i);
        }
    }

    public bool HasSchema(string? schemaName)
    {
        if (IsMainSchema(schemaName))
            return true;
        foreach (string name in AttachedSchemaNames)
        {
            if (SqlIdentifier.Equals(name, schemaName))
                return true;
        }
        return false;
    }

    public string CanonicalSchema(string? schemaName)
    {
        if (IsMainSchema(schemaName))
            return "main";
        foreach (string name in AttachedSchemaNames)
        {
            if (SqlIdentifier.Equals(name, schemaName))
                return name;
        }
        throw new SatsaviException($"unknown database {schemaName}", ResultCode.Error);
    }

    public IEnumerable<string> SearchOrder()
    {
        if (HasSchema(TempSchemaName))
            yield return TempSchemaName;
        yield return "main";
        foreach (string name in AttachedSchemaNames)
        {
            if (!SqlIdentifier.Equals(name, TempSchemaName))
                yield return name;
        }
    }

    public const string TempSchemaName = "temp";

    internal static Action<object>? TempSchemaFactory { get; set; }

    internal object? TempSchemaOwner { get; set; }

    public string EnsureTempSchema()
    {
        if (!HasSchema(TempSchemaName) && TempSchemaOwner is { } owner)
            TempSchemaFactory?.Invoke(owner);
        if (!HasSchema(TempSchemaName))
            throw new SatsaviException("temporary objects are not available on this connection", ResultCode.Error);
        return TempSchemaName;
    }

    public string? SearchSchemaOf(string tableName)
    {
        bool mainCatalog = SqlIdentifier.Equals(tableName, SchemaTableNames.Master);
        foreach (string schemaName in SearchOrder())
        {
            if (mainCatalog && SqlIdentifier.Equals(schemaName, TempSchemaName))
                continue;
            if (FindTable(tableName, schemaName) != null)
                return schemaName;
        }
        return null;
    }

    public string? SearchSchemaOfIndex(string indexName)
    {
        foreach (string schemaName in SearchOrder())
        {
            if (FindIndex(indexName, schemaName) != null)
                return schemaName;
        }
        return null;
    }

    public string? SearchSchemaOfTrigger(string triggerName)
    {
        foreach (string schemaName in SearchOrder())
        {
            if (FindTrigger(triggerName, schemaName) != null)
                return schemaName;
        }
        return null;
    }

    public TableInfo? FindTableByKey(string key)
        => _tables.TryGetValue(key, out var table) ? table : null;

    public TableInfo? FindTable(string name, string schema = "main")
        => _tables.TryGetValue(QualifiedKey(schema, name), out var table) ? table : null;

    public TableInfo? FindTableInSchema(string name, string schemaName) => FindTable(name, schemaName);

    public TableInfo? TableOf(IndexInfo index) => FindTable(index.TableName, index.Schema);

    public void AddTable(TableInfo t) { _tables[KeyOf(t)] = t; SchemaVersion++; }

    public void RemoveTable(string name, string schema = "main")
    { _tables.Remove(QualifiedKey(schema, name)); SchemaVersion++; }

    public IEnumerable<TableInfo> Tables => _tables.Values;
    public IEnumerable<TableInfo> AllTables() => _tables.Values;
    public bool HasTriggers => _triggers.Count != 0;

    internal void MarkVirtualTablesStale()
    {
        foreach (var table in _tables.Values)
        {
            if (table.ContentTable != null)
                table.ContentCacheStale = true;
        }
    }

    internal bool MarkVirtualTablesStale(string schemaName)
    {
        bool marked = false;
        foreach (var table in _tables.Values)
        {
            if (table.ContentTable == null || !SqlIdentifier.Equals(table.Schema, schemaName))
                continue;
            table.ContentCacheStale = true;
            marked = true;
        }
        return marked;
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
        AddTable(t);
    }

    public void RemoveSchema(string schemaName)
    {
        foreach (string indexName in _indexes.Values
            .Where(index => SqlIdentifier.Equals(index.Schema, schemaName))
            .Select(static index => index.Name).ToArray())
            DropIndex(indexName);
        foreach (TriggerInfo trigger in _triggers.Values
            .Where(trigger => SqlIdentifier.Equals(trigger.Schema, schemaName) ||
                SqlIdentifier.Equals(trigger.TableSchema, schemaName))
            .ToArray())
            DropTrigger(trigger.Name, trigger.Schema);
        string[] keys = _tables
            .Where(pair => SqlIdentifier.Equals(pair.Value.Schema, schemaName))
            .Select(static pair => pair.Key).ToArray();
        foreach (string key in keys)
            _tables.Remove(key);
        SchemaVersion++;
        StatisticsVersion++;
    }

    public IndexKeyOrder IndexKeyOrderOf(string? schema)
    {
        if (IsMainSchema(schema))
            return _mainIndexKeyOrder;
        return _databases?.IndexKeyOrders != null && _databases.IndexKeyOrders.TryGetValue(schema!, out var order)
            ? order
            : IndexKeyOrder.Legacy;
    }

    internal void SetIndexKeyOrder(string? schema, IndexKeyOrder order)
    {
        if (IsMainSchema(schema))
        {
            _mainIndexKeyOrder = order;
            return;
        }
        var databases = _databases ??= new DatabaseList();
        (databases.IndexKeyOrders ??= new Dictionary<string, IndexKeyOrder>(SqlIdentifier.Comparer))[schema!] = order;
    }

    public void AddIndex(IndexInfo idx)
    {
        _indexes[idx.Name] = idx;
        string tableKey = idx.TableKey;
        if (!_indexesByTable.TryGetValue(tableKey, out var list))
            _indexesByTable[tableKey] = list = new List<IndexInfo>();
        list.Add(idx);
    }

    public IndexInfo? FindIndex(string key)
        => _indexes.TryGetValue(key, out var idx) ? idx : null;

    public IndexInfo? FindIndex(string name, string? schema)
        => FindIndex(QualifiedKey(schema, name));

    public IEnumerable<IndexInfo> AllIndexes() => _indexes.Values;

    public IEnumerable<IndexInfo> IndexesInSchema(string schema)
        => _indexes.Values.Where(index => SqlIdentifier.Equals(index.Schema, schema));

    internal void ResetMainSchema()
    {
        foreach (string indexName in _indexes.Values
            .Where(static index => IsMainSchema(index.Schema))
            .Select(static index => index.Name).ToArray())
            DropIndex(indexName);
        foreach (TriggerInfo trigger in _triggers.Values
            .Where(static trigger => IsMainSchema(trigger.Schema))
            .ToArray())
            DropTrigger(trigger.Name, trigger.Schema);
        foreach (string key in _tables
            .Where(static pair => IsMainSchema(pair.Value.Schema))
            .Select(static pair => pair.Key).ToArray())
            _tables.Remove(key);
        SchemaVersion++;
        StatisticsVersion++;
    }

    public void DropIndex(string key)
    {
        if (_indexes.TryGetValue(key, out var idx))
        {
            _indexes.Remove(key);
            if (_indexesByTable.TryGetValue(idx.TableKey, out var list))
                list.Remove(idx);
        }
    }

    public IReadOnlyList<IndexInfo> IndexesForTable(TableInfo table)
        => !table.IsTransient && _indexesByTable.TryGetValue(KeyOf(table), out var list)
            ? list
            : Array.Empty<IndexInfo>();

    public void RefreshStatistics(string schemaName)
    {
        foreach (var idx in _indexes.Values)
        {
            if (!SqlIdentifier.Equals(idx.Schema, schemaName))
                continue;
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
                if (idx.CompareKeys(previous, current, prefix) != 0)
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
        _triggers[QualifiedKey(trig.Schema, trig.Name)] = trig;
        string tableKey = QualifiedKey(trig.TableSchema, trig.Table);
        if (!_triggersByTable.TryGetValue(tableKey, out var list))
            _triggersByTable[tableKey] = list = new List<TriggerInfo>();
        list.Add(trig);
    }

    public bool TriggerExists(string name, string schema = "main")
        => _triggers.ContainsKey(QualifiedKey(schema, name));

    public TriggerInfo? FindTrigger(string name, string? schema = "main")
        => _triggers.TryGetValue(QualifiedKey(schema, name), out var trigger) ? trigger : null;

    public IEnumerable<TriggerInfo> AllTriggers() => _triggers.Values;

    public IReadOnlyList<TriggerInfo> TriggersOnTable(TableInfo table)
        => _triggersByTable.TryGetValue(KeyOf(table), out var list)
            ? list.ToArray()
            : Array.Empty<TriggerInfo>();

    internal void RenameTable(TableInfo table, string newName)
    {
        string oldKey = KeyOf(table);
        _tables.Remove(oldKey);
        table.Name = newName;
        string newKey = KeyOf(table);
        _tables[newKey] = table;
        if (_indexesByTable.Remove(oldKey, out var indexes))
        {
            foreach (var index in indexes)
                index.TableName = newName;
            _indexesByTable[newKey] = indexes;
        }

        if (_triggersByTable.Remove(oldKey, out var triggers))
        {
            foreach (var trigger in triggers)
                trigger.Table = newName;
            _triggersByTable[newKey] = triggers;
        }

        SchemaVersion++;
    }

    internal void ReplaceTable(TableInfo current, TableInfo replacement)
    {
        string key = KeyOf(current);
        if (_tables.TryGetValue(key, out var existing) && ReferenceEquals(existing, current))
            _tables[key] = replacement;
        SchemaVersion++;
    }

    internal void ReplaceTrigger(TriggerInfo current, TriggerInfo replacement)
    {
        DropTrigger(current.Name, current.Schema);
        AddTrigger(replacement);
    }

    public void DropTrigger(string name, string schema = "main")
    {
        if (_triggers.TryGetValue(QualifiedKey(schema, name), out var trig))
        {
            _triggers.Remove(QualifiedKey(schema, name));
            if (_triggersByTable.TryGetValue(QualifiedKey(trig.TableSchema, trig.Table), out var list))
                list.Remove(trig);
        }
    }

    public IEnumerable<TriggerInfo> TriggersForTable(TableInfo table, TriggerEvent evt, TriggerTiming timing,
        IReadOnlyList<string>? updatedCols = null)
        => TriggersForTable(KeyOf(table), evt, timing, updatedCols);

    public IEnumerable<TriggerInfo> TriggersForTable(string tableKey, TriggerEvent evt, TriggerTiming timing,
        IReadOnlyList<string>? updatedCols = null)
    {
        if (!_triggersByTable.TryGetValue(tableKey, out var candidates))
            yield break;

        HashSet<string>? updatedColSet = null;
        for (int position = candidates.Count - 1; position >= 0; position--)
        {
            TriggerInfo tr = candidates[position];
            if (tr.Event != evt || tr.Timing != timing) continue;
            if (evt == TriggerEvent.Update && tr.UpdateCols != null && tr.UpdateCols.Count > 0
                && updatedCols != null && updatedCols.Count > 0)
            {
                if (updatedColSet == null)
                {
                    updatedColSet = new HashSet<string>(updatedCols.Count, SqlIdentifier.Comparer);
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

    internal bool HasTriggerForTable(TableInfo table, TriggerEvent evt, TriggerTiming? timing = null)
        => HasTriggerForTable(KeyOf(table), evt, timing);

    internal bool HasTriggerForTable(string tableKey, TriggerEvent evt, TriggerTiming? timing = null)
    {
        if (!_triggersByTable.TryGetValue(tableKey, out var candidates))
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
