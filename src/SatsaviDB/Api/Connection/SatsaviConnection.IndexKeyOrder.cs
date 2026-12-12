using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal bool BeginIndexKeyOrderUpgrade(string schemaName, uint schemaFormat)
    {
        bool upgrade = schemaFormat < FileFormatVersion.CollatedIndexOrder;
        if (!upgrade && Schema.IndexKeyOrderOf(schemaName) == IndexKeyOrder.Collated)
            return false;
        var indexes = Schema.IndexesInSchema(schemaName).ToArray();
        if (upgrade && indexes.Length == 0)
            return false;

        foreach (var index in indexes)
            AdoptCollatedKeyOrder(index, sortEntries: upgrade);
        Schema.SetIndexKeyOrder(schemaName, IndexKeyOrder.Collated);
        ClearQueryPlanCache();
        InvalidateSchemaKey();
        return upgrade;
    }

    private void AdoptCollatedKeyOrder(IndexInfo index, bool sortEntries)
    {
        var table = Schema.TableOf(index);
        index.UseKeyOrder(IndexKeyOrder.Collated);
        if (table != null)
            index.ReapplyColumns(table);
        if (index.RootPage > 0)
        {
            index.MarkStorageStale();
            return;
        }

        if (!sortEntries)
            return;
        int keyCount = index.Columns.Count;
        index.Entries.Sort((left, right) =>
        {
            int comparison = index.CompareKeys(left.Keys, right.Keys, keyCount);
            return comparison != 0 ? comparison : left.Rowid.CompareTo(right.Rowid);
        });
        index.InvalidateExactKeyCache();
        if (index.Unique && index.HasDuplicateKey())
            throw VdbeExecutor.UniqueConstraintException(index);
    }

    private bool AppendIndexOrderError(System.Text.StringBuilder sb, IndexInfo index)
    {
        if (_btree == null || index.RootPage <= 0)
            return true;
        var rc = PersistentIndexStore.FindOutOfOrderEntry(_btree, index, out long entryNumber);
        if (rc != ResultCode.OK)
        {
            AppendIntegrityError(sb, $"Index \"{index.Name}\" cannot be read: {rc}");
            return false;
        }
        if (entryNumber < 0)
            return true;
        AppendIntegrityError(sb, $"Index \"{index.Name}\" entry {entryNumber} is out of order");
        return false;
    }
}
