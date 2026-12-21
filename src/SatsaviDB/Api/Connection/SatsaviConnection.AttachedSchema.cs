using SatsaviDB.Compiler;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private const int MaxAttachedSchemaLoadAttempts = 100;

    private static void CreateTempDatabaseFor(object owner)
        => ((SatsaviConnection)owner).CreateTempDatabase();

    internal bool StorageOnly { get; init; }

    private void LoadAttachedSchema(AttachedDatabase database)
    {
        for (int attempt = 0; ; attempt++)
        {
            uint before = ReadAttachedSchemaCookie(database);
            Schema.RemoveSchema(database.Name);
            bool wasLoading = _loadingSchema;
            _loadingSchema = true;
            try
            {
                ReadInOneSnapshot(database.Btree, keepSnapshot: false, () =>
                {
                    LoadSchema(database.Name);
                    LoadPersistedStatistics(database.Name);
                });
            }
            finally
            {
                _loadingSchema = wasLoading;
            }
            uint after = ReadAttachedSchemaCookie(database);
            if (before == after)
            {
                database.ObservedSchemaCookie = after;
                database.ObservedStorageGeneration = database.Storage.StorageGeneration;
                database.SchemaReloadRequired = false;
                return;
            }
            if (attempt == MaxAttachedSchemaLoadAttempts)
                throw new SatsaviException($"Cannot read the schema of database {database.Name}.", ResultCode.Busy);
        }
    }

    private static uint ReadAttachedSchemaCookie(AttachedDatabase database)
    {
        BTree btree = database.Btree;
        bool began = btree.TxnState() == (int)TransactionStatePublic.None;
        if (began)
        {
            var beginRc = btree.BeginTrans(0, out _);
            if (beginRc != ResultCode.OK)
                throw new SatsaviException($"Cannot read the schema of database {database.Name}: {beginRc}.", beginRc);
        }
        try
        {
            var rc = btree.ReadSchemaCookie(out uint cookie);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot read the schema of database {database.Name}: {rc}.", rc);
            return cookie;
        }
        finally
        {
            if (began)
            {
                btree.Commit();
                btree.ReleaseIdleReadSnapshot();
            }
        }
    }

    private int AttachedDatabaseCount()
    {
        int count = 0;
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (!DdlCompiler.IsTempSchema(database.Name))
                count++;
        }
        return count;
    }

    private void CreateTempDatabase()
    {
        if (!_open || StorageOnly || FindAttachedDatabase(DatabaseSchema.TempSchemaName) != null)
            return;
        var storage = new SatsaviConnection(":memory:") { StorageOnly = true };
        storage.Open();
        var database = new AttachedDatabase(DatabaseSchema.TempSchemaName, "", storage);
        AddAttachedDatabase(database);
        Schema.RegisterSchema(DatabaseSchema.TempSchemaName);
        AddCatalogTables(DatabaseSchema.TempSchemaName);
        ClearQueryPlanCache();
    }

    private void ReloadAttachedSchema(AttachedDatabase database)
    {
        ClearQueryPlanCache();
        LoadAttachedSchema(database);
    }

    private ResultCode RefreshAttachedSnapshots(out bool schemaChanged)
    {
        schemaChanged = false;
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.SchemaReloadRequired)
            {
                ReloadAttachedSchema(database);
                schemaChanged = true;
                continue;
            }
            if (InExplicitTransaction || database.IsMemory ||
                database.Btree.TxnState() != (int)TransactionStatePublic.None)
                continue;
            var rc = database.Storage.RefreshReadSnapshot(out _);
            if (rc != ResultCode.OK)
                return rc;
            rc = ObserveAttachedStorage(database, out bool reloaded);
            if (rc != ResultCode.OK)
                return rc;
            schemaChanged |= reloaded;
        }
        return ResultCode.OK;
    }

    private ResultCode ObserveAttachedStorage(AttachedDatabase database, out bool reloaded)
    {
        reloaded = false;
        if (database.Storage.StorageGeneration == database.ObservedStorageGeneration)
            return ResultCode.OK;
        database.ObservedStorageGeneration = database.Storage.StorageGeneration;
        var rc = database.Btree.ReadSchemaCookie(out uint cookie);
        if (rc != ResultCode.OK)
            return rc;
        if (cookie != database.ObservedSchemaCookie)
        {
            ReloadAttachedSchema(database);
            reloaded = true;
            return ResultCode.OK;
        }
        RebaseAttachedLogicalState(database);
        return ResultCode.OK;
    }

    private void RebaseAttachedLogicalState(AttachedDatabase database)
    {
        if (Schema.MarkVirtualTablesStale(database.Name))
            InvalidateFtsCaches();
        foreach (IndexInfo index in Schema.IndexesInSchema(database.Name).ToArray())
        {
            if (index.RootPage > 0)
                index.MarkStorageStale();
            else if (CanRebuildSimpleIndex(index))
                RebuildSimpleIndexEntries(index);
        }
    }

    internal ResultCode SynchronizeAttachedStorage()
    {
        if (_btree == null || _openedDataSource == ":memory:")
            return ResultCode.OK;
        return SynchronizeWithStorageSnapshot(out _);
    }

    internal BTree? BtreeForSchema(string? schemaName)
    {
        if (DatabaseSchema.IsMainSchema(schemaName))
            return _btree;
        return FindAttachedDatabase(schemaName!)?.Storage.Btree;
    }

    private void RestoreAttachedSchemasAfterFailedDdl()
    {
        foreach (AttachedDatabase database in _attachedDatabases)
            ReloadAttachedSchema(database);
    }
}
