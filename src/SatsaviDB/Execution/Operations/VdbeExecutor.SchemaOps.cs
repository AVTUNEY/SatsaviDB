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
            registers[op.P2].SetInt64(value);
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
        btree?.UpdateMeta(op.P3, (uint)registers[op.P2].I);
        return true;
    }

    private void ExecuteIntegrityCheck(in VdbeOp op, Mem[] registers)
    {
        string result = "ok";
        if (_v.Db is SatsaviConnection connection)
        {
            var schema = connection.Schema;
            var errors = new StringBuilder(512);
            foreach (var table in schema.AllTables())
            {
                if (!SatsaviDB.Compiler.DatabaseSchema.IsMainSchema(table.Schema))
                    continue;
                for (int foreignKeyIndex = 0; foreignKeyIndex < table.ForeignKeys.Count; foreignKeyIndex++)
                {
                    var foreignKey = table.ForeignKeys[foreignKeyIndex];
                    var parentTable = schema.FindTable(foreignKey.ParentTable);
                    string parentPrimaryKey;
                    if (foreignKey.ParentColName != null)
                    {
                        parentPrimaryKey = foreignKey.ParentColName;
                    }
                    else if (parentTable != null)
                    {
                        var primaryKeyColumn = parentTable.PkColumnIndex >= 0
                            ? parentTable.Columns[parentTable.PkColumnIndex]
                            : parentTable.Columns.Count > 0
                                ? parentTable.Columns[0]
                                : null;
                        parentPrimaryKey = primaryKeyColumn?.Name ?? "rowid";
                    }
                    else
                    {
                        parentPrimaryKey = "rowid";
                    }

                    string childColumn = table.Columns.Count > foreignKey.LocalColIndex
                        ? table.Columns[foreignKey.LocalColIndex].Name
                        : "rowid";
                    string sql =
                        $"SELECT 1 FROM main.\"{table.Name}\" AS child WHERE child.\"{childColumn}\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM main.\"{foreignKey.ParentTable}\" AS parent WHERE parent.\"{parentPrimaryKey}\" = child.\"{childColumn}\") LIMIT 1";
                    try
                    {
                        using var check = connection.Prepare(sql);
                        check.Vdbe.NoAutoCommit = true;
                        if (check.Step() == StepResult.Row)
                        {
                            if (errors.Length > 0)
                                errors.Append('\n');
                            errors.Append(
                                $"FOREIGN KEY constraint violation in table \"{table.Name}\" referencing \"{foreignKey.ParentTable}\"");
                        }
                    }
                    catch
                    {
                    }
                }
            }

            connection.AppendIndexIntegrityErrors(errors);
            connection.AppendBTreeIntegrityErrors(errors);
            if (errors.Length > 0)
                result = errors.ToString();
        }

        byte[] bytes = Encoding.UTF8.GetBytes(result);
        registers[op.P2].SetString(bytes, bytes.Length);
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
