using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal void MoveRootPages(string schemaName, IReadOnlyDictionary<uint, uint> newRoots)
    {
        _nextRowidCache.Clear();
        foreach (TableInfo table in Schema.AllTables())
        {
            if (SqlIdentifier.Equals(table.Schema, schemaName))
                table.RootPage = MovedRoot(table.RootPage, newRoots);
        }
        foreach (IndexInfo index in Schema.IndexesInSchema(schemaName))
        {
            index.RootPage = MovedRoot(index.RootPage, newRoots);
            index.TableRootPage = MovedRoot(index.TableRootPage, newRoots);
        }
    }

    internal void VacuumInto(string schemaName, string destinationPath)
    {
        BTree source = BtreeForSchema(schemaName) ??
            throw new SatsaviException($"unknown database {schemaName}", ResultCode.Error);
        string fullPath = Path.GetFullPath(destinationPath);
        if (File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            throw new SatsaviException("output file already exists", ResultCode.Error);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!Directory.Exists(directory))
            throw new SatsaviException($"unable to open database: {destinationPath}", ResultCode.CantOpen);

        string staged = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.vacuum-{Guid.NewGuid():N}.tmp");
        try
        {
            WriteCompactCopy(source, staged);
            File.Move(staged, fullPath, overwrite: true);
        }
        finally
        {
            DeleteRestoreArtifacts(staged);
        }
    }

    private static void WriteCompactCopy(BTree source, string path)
    {
        bool began = source.TxnState() == (int)TransactionStatePublic.None;
        ResultCode rc = began ? source.BeginTrans(0, out _) : ResultCode.OK;
        if (rc != ResultCode.OK)
            throw new SatsaviException($"cannot VACUUM INTO '{path}': {rc}", rc);
        try
        {
            using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            rc = source.WriteCompactCopy(destination);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"cannot VACUUM INTO '{path}': {rc}", rc);
            destination.Flush(flushToDisk: true);
        }
        finally
        {
            if (began)
            {
                source.Commit();
                source.ReleaseIdleReadSnapshot();
            }
        }
    }

    private static int MovedRoot(int root, IReadOnlyDictionary<uint, uint> newRoots)
        => root > 0 && newRoots.TryGetValue((uint)root, out uint moved) ? (int)moved : root;
}
