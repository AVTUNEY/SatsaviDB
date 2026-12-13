using SatsaviDB.Compiler;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Statistics;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private bool _loadingSchema;

    internal void ObserveOwnSchemaCookie()
    {
        if (_btree?.ReadSchemaCookie(out uint schemaCookie) == ResultCode.OK)
            _observedSchemaCookie = schemaCookie;
    }

    internal ResultCode RefreshReadSnapshot(out bool schemaChanged)
    {
        var rc = RefreshMainReadSnapshot(out schemaChanged);
        if (rc != ResultCode.OK || _attachedDatabases.Count == 0 || _loadingSchema)
            return rc;
        rc = RefreshAttachedSnapshots(out bool attachedChanged);
        schemaChanged |= attachedChanged;
        return rc;
    }

    private ResultCode RefreshMainReadSnapshot(out bool schemaChanged)
    {
        schemaChanged = false;
        if (_btree == null || InExplicitTransaction || _openedDataSource == ":memory:")
            return ResultCode.OK;

        var rc = _btree.AcquireStatementSnapshot();
        if (rc != ResultCode.OK || _loadingSchema) return rc;
        return SynchronizeWithStorageSnapshot(out schemaChanged);
    }

    private void LoadSchemaAndStatistics()
    {
        if (StorageOnly)
            return;
        _loadingSchema = true;
        try
        {
            ReadInOneSnapshot(_btree!, keepSnapshot: false, () =>
            {
                ObserveOwnSchemaCookie();
                LoadSchema();
                LoadPersistedStatistics();
            });
        }
        finally
        {
            _loadingSchema = false;
        }
    }

    private void ReadInOneSnapshot(BTree btree, bool keepSnapshot, Action read)
    {
        if (InExplicitTransaction || btree.TxnState() != (int)TransactionStatePublic.None)
        {
            read();
            return;
        }

        bool mainWasIdle = _btree!.TxnState() == (int)TransactionStatePublic.None;
        var rc = btree.BeginTrans(0, out _);
        if (rc != ResultCode.OK)
            throw new SatsaviException($"Cannot read the database schema: {rc}.", rc);
        InExplicitTransaction = true;
        bool completed = false;
        try
        {
            read();
            completed = true;
        }
        finally
        {
            InExplicitTransaction = false;
            if (completed && keepSnapshot)
            {
                btree.EndReadKeepingSnapshot();
                mainWasIdle &= !ReferenceEquals(btree, _btree);
            }
            else
            {
                EndSchemaRead(btree);
            }
            if (mainWasIdle)
                EndSchemaRead(_btree);
        }
    }

    private static void EndSchemaRead(BTree btree)
    {
        if (btree.TxnState() == (int)TransactionStatePublic.Read)
            btree.Commit();
        btree.ReleaseIdleReadSnapshot();
    }

    private ResultCode SynchronizeWithStorageSnapshot(out bool schemaChanged)
        => _btree!.UsesWal
            ? SynchronizeWithWalSnapshot(out schemaChanged)
            : SynchronizeWithRollbackSnapshot(out schemaChanged);

    private ResultCode SynchronizeWithWalSnapshot(out bool schemaChanged)
    {
        schemaChanged = false;
        long version = _btree!.WalSnapshotVersion;
        ulong sequence = _btree.WalSnapshotSequence;
        if (version == _observedWalVersion && sequence == _observedWalSequence)
            return ResultCode.OK;
        _observedWalVersion = version;
        _observedWalSequence = sequence;
        return AdoptStatementSnapshot(out schemaChanged);
    }

    private ResultCode SynchronizeWithRollbackSnapshot(out bool schemaChanged)
    {
        schemaChanged = false;
        long changeCount = _btree!.ExternalChangeCount;
        if (changeCount == _observedExternalChangeCount)
            return ResultCode.OK;
        _observedExternalChangeCount = changeCount;
        var rc = AdoptStatementSnapshot(out schemaChanged);
        if (rc != ResultCode.OK || !_btree.UsesWal)
            return rc;
        rc = SynchronizeWithWalSnapshot(out bool walSchemaChanged);
        schemaChanged |= walSchemaChanged;
        return rc;
    }

    private ResultCode AdoptStatementSnapshot(out bool schemaChanged)
    {
        ResultCode result = ResultCode.OK;
        bool reloaded = false;
        ReadInOneSnapshot(_btree!, keepSnapshot: true, () =>
        {
            result = ReloadSchemaIfCookieChanged(out reloaded);
            if (result == ResultCode.OK && !reloaded)
                RebaseLogicalStorageState();
        });
        schemaChanged = reloaded;
        return result;
    }

    private ResultCode ReloadSchemaForWriter(out bool schemaChanged)
    {
        if (_btree!.UsesWal)
            return ReloadSchemaIfCookieChanged(out schemaChanged);
        schemaChanged = false;
        var rc = _btree.AcquireStatementSnapshot();
        return rc == ResultCode.OK
            ? SynchronizeWithRollbackSnapshot(out schemaChanged)
            : rc;
    }

    private void SynchronizeExplicitTransactionSnapshot()
    {
        if (_btree == null || _openedDataSource == ":memory:")
            return;
        var rc = SynchronizeWithStorageSnapshot(out _);
        if (rc != ResultCode.OK)
            throw new SatsaviException($"Cannot read the schema for the new transaction: {rc}.", rc);
    }

    private ResultCode ReloadSchemaIfCookieChanged(out bool schemaChanged)
    {
        schemaChanged = false;
        var rc = _btree!.ReadSchemaCookie(out uint schemaCookie);
        if (rc != ResultCode.OK || schemaCookie == _observedSchemaCookie)
            return rc;
        schemaChanged = true;
        _observedSchemaCookie = schemaCookie;
        ReloadMainSchema();
        return ResultCode.OK;
    }

    private void ReloadMainSchema()
    {
        StorageGeneration++;
        _nextRowidCache.Clear();
        if (StorageOnly)
            return;
        Schema.ResetMainSchema();
        ClearQueryPlanCache();
        LoadSchemaAndStatistics();
    }

    internal void SetForeignKeysEnabled(bool enabled)
    {
        if (InExplicitTransaction || Schema.ForeignKeysEnabled == enabled)
            return;
        Schema.ForeignKeysEnabled = enabled;
        ClearQueryPlanCache();
    }

    internal void SetRecursiveTriggers(bool enabled)
    {
        if (Schema.RecursiveTriggers == enabled)
            return;
        Schema.RecursiveTriggers = enabled;
        ClearQueryPlanCache();
    }

    internal void NoteSchemaChanged()
    {
        if (InExplicitTransaction || _currentTransaction?.IsActive == true)
            _schemaChangedInTransaction = true;
    }

    internal void RestoreSchemaAfterFailedDdl()
    {
        if (_btree == null || IsPoisoned)
            return;
        if (InExplicitTransaction)
            _schemaChangedInTransaction = true;
        ReloadMainSchema();
        ObserveOwnSchemaCookie();
        RestoreAttachedSchemasAfterFailedDdl();
    }

    private void RebaseLogicalStorageState()
    {
        StorageGeneration++;
        _nextRowidCache.Clear();
        InvalidateFtsCaches();
        MarkVirtualTablesStale();
        foreach (var index in Schema.AllIndexes().ToArray())
        {
            if (!DatabaseSchema.IsMainSchema(index.Schema))
                continue;
            if (index.RootPage > 0)
                index.MarkStorageStale();
            else if (CanRebuildSimpleIndex(index))
                RebuildSimpleIndexEntries(index);
        }
    }

    internal void EnsurePersistentIndexCurrent(IndexInfo index)
    {
        if (index.RootPage <= 0 || index.StorageCurrent)
            return;
        BTree btree = BtreeForSchema(index.Schema) ??
            throw new SatsaviException($"unknown database {index.Schema}", ResultCode.Error);
        var rc = PersistentIndexStore.Load(btree, index);
        if (rc != ResultCode.OK)
            throw new SatsaviException(
                $"Cannot materialize persistent index '{index.Name}'.", rc);
    }

    internal void RefreshIndexStatistics()
    {
        foreach (var index in Schema.AllIndexes())
            EnsurePersistentIndexCurrent(index);
        Schema.RefreshStatistics();
    }

    internal void PersistStatistics()
    {
        var records = CollectStatisticsRecords();
        ExecuteStatisticsNonQuery(
            $"CREATE TABLE IF NOT EXISTS main.{SchemaTableNames.StatTable1}(" +
            "id INTEGER PRIMARY KEY, stat_key TEXT, row_count INTEGER, distinct_counts TEXT)");
        ExecuteStatisticsNonQuery($"DELETE FROM main.{SchemaTableNames.StatTable1}");

        using var insert = CreateCommand();
        insert.BypassOperationLease = true;
        insert.CommandText =
            $"INSERT INTO main.{SchemaTableNames.StatTable1} VALUES (?1, ?2, ?3, ?4)";
        insert.Prepare();
        var id = insert.Parameters.AddWithValue("?1", 0L);
        var key = insert.Parameters.AddWithValue("?2", string.Empty);
        var rowCount = insert.Parameters.AddWithValue("?3", 0L);
        var distinct = insert.Parameters.AddWithValue("?4", string.Empty);
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            id.SetInt64(i + 1);
            key.SetText(record.Key);
            rowCount.SetInt64(record.Rows);
            distinct.SetText(record.Distinct);
            insert.ExecuteNonQuery();
        }
        LoadPersistedStatistics();
    }

    private List<(string Key, long Rows, string Distinct)> CollectStatisticsRecords()
    {
        var records = new List<(string Key, long Rows, string Distinct)>();
        foreach (var table in Schema.Tables)
        {
            if (!DatabaseSchema.IsMainSchema(table.Schema) || table.Statistics == null ||
                SqlIdentifier.Equals(table.Name, SchemaTableNames.Master) ||
                SqlIdentifier.Equals(table.Name, SchemaTableNames.StatTable1))
                continue;
            records.Add(("table:" + table.Name, table.Statistics.RowCount, string.Empty));
        }
        foreach (var index in Schema.IndexesInSchema("main"))
        {
            if (index.Statistics == null) continue;
            records.Add(("index:" + index.Name, index.Statistics.RowCount,
                string.Join(',', index.Statistics.DistinctPrefixCounts)));
        }
        return records;
    }

    private void ExecuteStatisticsNonQuery(string sql)
    {
        using var command = new SatsaviCommand
        {
            Connection = this,
            CommandText = sql,
            BypassOperationLease = true,
        };
        command.ExecuteNonQuery();
    }

    private void LoadPersistedStatistics()
    {
        if (Schema.FindTable(SchemaTableNames.StatTable1) == null) return;

        bool loaded = false;
        using var command = CreateCommand();
        command.BypassOperationLease = true;
        command.CommandText =
            $"SELECT stat_key, row_count, distinct_counts FROM main.{SchemaTableNames.StatTable1}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string statKey = reader.GetString(0) ?? string.Empty;
            long rows = reader.GetInt64(1);
            string distinctText = reader.IsDBNull(2)
                ? string.Empty
                : reader.GetString(2) ?? string.Empty;
            if (statKey.StartsWith("table:", StringComparison.Ordinal))
            {
                var table = Schema.FindTable(statKey[6..]);
                if (table == null) continue;
                table.Statistics = new TableStatistics(table.Name) { RowCount = rows };
                loaded = true;
            }
            else if (statKey.StartsWith("index:", StringComparison.Ordinal))
            {
                var index = Schema.FindIndex(statKey[6..]);
                if (index == null) continue;
                long[] distinctCounts = distinctText.Length == 0
                    ? Array.Empty<long>()
                    : distinctText.Split(',')
                        .Select(static value => long.Parse(
                            value, System.Globalization.CultureInfo.InvariantCulture))
                        .ToArray();
                index.Statistics = new IndexStatistics
                {
                    RowCount = rows,
                    DistinctPrefixCounts = distinctCounts,
                };
                loaded = true;
            }
        }
        if (loaded) Schema.MarkStatisticsLoaded();
    }

    internal void ReloadIndexesAfterStorageRollback()
    {
        if (_btree == null) return;
        _nextRowidCache.Clear();
        MarkVirtualTablesStale();
        if (_schemaChangedInTransaction)
        {
            RestoreSchemaAfterFailedDdl();
            return;
        }
        foreach (var index in Schema.AllIndexes().ToArray())
        {
            index.Entries.Clear();
            index.InvalidateExactKeyCache();
            if (index.RootPage > 0)
                index.MarkStorageStale();
            else if (CanRebuildSimpleIndex(index))
                RebuildSimpleIndexEntries(index);
        }
    }
}
