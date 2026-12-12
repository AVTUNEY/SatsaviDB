using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteUpgradeIndexKeyOrder(in VdbeOp op, out bool skip)
    {
        skip = true;
        if (_v.Db is not SatsaviConnection connection)
            return true;
        string schemaName = op.P4.Z ?? "main";
        if (!TryResolveDatabaseBtree(schemaName, write: true, out BTree? btree))
            return false;
        if (btree == null)
            return true;
        btree.GetMeta(BTreeConstants.FileFormat, out uint schemaFormat);
        skip = !connection.BeginIndexKeyOrderUpgrade(schemaName, schemaFormat);
        return true;
    }
}
