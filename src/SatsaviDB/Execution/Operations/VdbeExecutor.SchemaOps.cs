using System.Text;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteCreateBtree(in VdbeOp op, Mem[] registers)
    {
        string? schemaObjectName = op.P4.Z;
        string schemaOfObject = "main";
        BTree? target = _v.Btree;

        if (schemaObjectName != null && _v.Db is SatsaviConnection connection)
        {
            int separator = schemaObjectName.IndexOf('.');
            if (separator > 0)
            {
                string schemaName = schemaObjectName[..separator];
                string unqualifiedName = schemaObjectName[(separator + 1)..];
                var attachedBtree = connection.GetAttachedBtree(schemaName);
                if (attachedBtree != null)
                {
                    attachedBtree.BeginTrans(1, out _);
                    target = attachedBtree;
                    schemaObjectName = unqualifiedName;
                    schemaOfObject = schemaName;
                }
            }
        }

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
        if (schemaObjectName == null || _v.Db is not SatsaviConnection schemaConnection)
            return true;

        if (op.P3 == 1)
        {
            var index = schemaConnection.Schema.FindIndex(schemaObjectName);
            if (index != null)
                index.RootPage = (int)rootPage;
        }
        else
        {
            var table = schemaConnection.Schema.FindTable(schemaObjectName, schemaOfObject);
            if (table != null)
                table.RootPage = (int)rootPage;
        }

        return true;
    }

    private void ExecuteReadCookie(in VdbeOp op, Mem[] registers)
    {
        if (_v.Btree != null)
        {
            _v.Btree.GetMeta(op.P3, out uint value);
            registers[op.P2].SetInt64(value);
        }
        else
        {
            registers[op.P2].SetInt64(0);
        }
    }

    private void ExecuteSetCookie(in VdbeOp op, Mem[] registers)
    {
        _v.Btree?.UpdateMeta(op.P3, (uint)registers[op.P2].I);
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
        foreach (var index in schema.AllIndexes())
        {
            if (!index.Unique || !index.StorageCurrent || !index.HasDuplicateKey())
                continue;
            if (errors.Length > 0)
                errors.Append('\n');
            errors.Append("non-unique entry in index ").Append(index.Name);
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
