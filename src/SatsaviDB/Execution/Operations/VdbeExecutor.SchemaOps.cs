using System.Text;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteCreateBtree(in VdbeOp op, Mem[] registers)
    {
        string? schemaObjectName = op.P4.Z;
        var connection = _v.Db as SatsaviConnection;
        SatsaviDB.Compiler.IndexInfo? index = null;
        SatsaviDB.Compiler.TableInfo? table = null;
        string schemaOfObject = "main";
        if (schemaObjectName != null && connection != null)
        {
            if (op.P3 == 1)
            {
                index = connection.Schema.FindIndex(schemaObjectName);
                schemaOfObject = index?.Schema ?? "main";
            }
            else
            {
                int separator = schemaObjectName.IndexOf('.');
                if (separator > 0 && connection.Schema.HasSchema(schemaObjectName[..separator]))
                    schemaOfObject = schemaObjectName[..separator];
                table = connection.Schema.FindTableByKey(schemaObjectName);
            }
        }

        if (!TryResolveDatabaseBtree(schemaOfObject, write: true, out BTree? target))
            return false;
        if (target == null)
            return true;

        var rc = target.CreateTable(out uint rootPage, op.P1);
        if (rc != ResultCode.OK)
        {
            _v.ZErrMsg = $"CreateBtree failed: {rc}";
            _v.EVdbeState = VdbeState.Halt;
            _v.Rc = 1;
            return false;
        }

        registers[op.P2].SetInt64(rootPage);
        if (index != null)
            index.RootPage = (int)rootPage;
        if (table != null)
            table.RootPage = (int)rootPage;
        return true;
    }

    private bool TryResolveDatabaseBtree(string? schemaName, bool write, out BTree? btree)
    {
        btree = _v.Btree;
        if (SatsaviDB.Compiler.DatabaseSchema.IsMainSchema(schemaName) || _v.Db is not SatsaviConnection connection)
            return true;
        if (connection.FindAttachedDatabase(schemaName!) is not { } database)
        {
            SetExecutionError(ResultCode.Error, $"unknown database {schemaName}");
            return false;
        }
        if (!JoinAttachedDatabase(connection, database, write))
            return false;
        btree = database.Btree;
        return true;
    }

    private bool ExecuteReadCookie(in VdbeOp op, Mem[] registers)
    {
        if (!TryResolveDatabaseBtree(op.P4.Z, write: false, out BTree? btree))
            return false;
        if (btree != null)
        {
            btree.GetMeta(op.P3, out uint value);
            registers[op.P2].SetInt64((int)value);
        }
        else
        {
            registers[op.P2].SetInt64(0);
        }
        return true;
    }

    private bool ExecuteSetCookie(in VdbeOp op, Mem[] registers)
    {
        if (!TryResolveDatabaseBtree(op.P4.Z, write: true, out BTree? btree))
            return false;
        ResultCode rc = btree?.UpdateMeta(op.P3, (uint)registers[op.P2].I) ?? ResultCode.OK;
        if (rc == ResultCode.OK)
            return true;
        SetExecutionError(rc, $"cannot change the database header: {rc}");
        return false;
    }

    private void ExecuteIntegrityCheck(in VdbeOp op, Mem[] registers)
    {
        string result = "ok";
        if (_v.Db is SatsaviConnection connection)
        {
            var schema = connection.Schema;
            var errors = new StringBuilder(512);
            connection.AppendIndexIntegrityErrors(errors);
            AppendUniqueIndexErrors(schema, errors);
            connection.AppendRowidAliasIntegrityErrors(errors);
            connection.AppendBTreeIntegrityErrors(errors);
            if (errors.Length > 0)
                result = errors.ToString();
        }

        byte[] bytes = Encoding.UTF8.GetBytes(result);
        registers[op.P2].SetString(bytes, bytes.Length);
    }

    private static void AppendUniqueIndexErrors(SatsaviDB.Compiler.DatabaseSchema schema, StringBuilder errors)
    {
        foreach (var index in schema.IndexesInSchema("main"))
        {
            if (!index.Unique || !index.StorageCurrent || !index.HasDuplicateKey())
                continue;
            if (errors.Length > 0)
                errors.Append('\n');
            errors.Append("non-unique entry in index ").Append(SatsaviDB.Compiler.CatalogWriter.NameOf(index));
        }
    }

    private void ExecuteDropTable(in VdbeOp op)
    {
        string? name = op.P4.Z;
        if (name != null && _v.Db is SatsaviConnection connection)
            connection.Schema.RemoveTable(name, op.P2 == 0 ? "main" : "temp");
    }

    private void ExecuteDropIndex(in VdbeOp op)
    {
        string? name = op.P4.Z;
        if (name != null && _v.Db is SatsaviConnection connection)
            connection.Schema.DropIndex(name);
    }

    private void ExecuteDropTrigger(in VdbeOp op)
    {
        string? name = op.P4.Z;
        if (name != null && _v.Db is SatsaviConnection connection)
            connection.Schema.DropTrigger(name);
    }

    private static void ExecuteLoadAnalysis(in VdbeOp op)
    {
    }

    private static void ExecuteParseSchema(in VdbeOp op)
    {
    }
}
