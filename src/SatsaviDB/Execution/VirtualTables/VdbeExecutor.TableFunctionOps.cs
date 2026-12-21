using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteJsonEachOpen(in VdbeOp op)
    {
        int cursorIndex = op.P1;
        EnsureCursor(cursorIndex);
        OpenJsonTableCursor(_v.ApCsr[cursorIndex], op.P2, op.P3,
            op.P4.Z?.EndsWith("_tree", StringComparison.OrdinalIgnoreCase) == true);
    }

    private void ExecuteTableFunctionOpen(in VdbeOp op)
    {
        int cursorIndex = op.P1;
        int argumentRegister = op.P2;
        int argumentCount = op.P3;
        string functionName = op.P4.Z ?? "";

        EnsureCursor(cursorIndex);
        VdbeCursor cursor = _v.ApCsr[cursorIndex];
        if (IsJsonTableFunction(functionName))
        {
            OpenJsonTableCursor(cursor, argumentRegister, argumentCount,
                functionName.EndsWith("_tree", StringComparison.OrdinalIgnoreCase));
            return;
        }

        if (cursor.PVCur is IDisposable disposableState)
            disposableState.Dispose();
        cursor.PVCur = null;
        ResetMaterializedTableCursor(cursor);

        if (SatsaviDB.Compiler.TableFunctions.IsPragma(functionName))
        {
            ReadPragmaRows(cursor, functionName, TextArgument(argumentRegister, argumentCount, 0),
                TextArgument(argumentRegister, argumentCount, 1));
        }
        else if (SqlIdentifier.Equals(functionName, "generate_series"))
        {
            long start = 0, stop = 0, step = 1;
            if (argumentCount >= 1) start = IntVal(_v.AMem[argumentRegister]);
            if (argumentCount >= 2) stop = IntVal(_v.AMem[argumentRegister + 1]);
            if (argumentCount >= 3)
            {
                step = IntVal(_v.AMem[argumentRegister + 2]);
                if (step == 0) step = 1;
            }

            var row = new Mem[1];
            row[0].Flags = MemFlags.Int;
            if (step > 0)
            {
                for (long value = start; value <= stop; value += step)
                    AddSeriesRow(cursor, row, value);
            }
            else
            {
                for (long value = start; value >= stop; value += step)
                    AddSeriesRow(cursor, row, value);
            }
        }
    }

    private string? TextArgument(int argumentRegister, int argumentCount, int index)
        => index < argumentCount ? MemAsJsonText(in _v.AMem[argumentRegister + index]) : null;

    private void ReadPragmaRows(VdbeCursor cursor, string functionName, string? argument, string? schema)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;
        if (SqlIdentifier.Equals(functionName, "pragma_table_info") && argument != null)
        {
            ReadTableInfo(cursor, connection.Schema, argument, schema);
            return;
        }

        string sql = SatsaviDB.Compiler.TableFunctions.PragmaStatement(functionName, argument, schema);
        SatsaviStatement pragma = GetOrPrepareStatement(connection, sql, sql);
        pragma.Vdbe.NoAutoCommit = true;
        while (StepSubquery(pragma))
            AddSerializedEphRow(cursor.EphRows!, pragma.Vdbe.PResultRow.AsSpan(0, pragma.Vdbe.NResColumn));
    }

    private static void ReadTableInfo(
        VdbeCursor cursor, SatsaviDB.Compiler.DatabaseSchema catalog, string tableName, string? schema)
    {
        if (catalog.FindTable(tableName, schema ?? catalog.SearchSchemaOf(tableName) ?? "main") is not { } table)
            return;
        var row = new Mem[6];
        foreach (SatsaviDB.Compiler.PragmaCompiler.TableInfoRow column in
                 SatsaviDB.Compiler.PragmaCompiler.TableInfoRows(table, catalog, extended: false))
        {
            row[0] = new Mem { Flags = MemFlags.Int, I = column.Position };
            row[1] = StringMem(column.Name);
            row[2] = StringMem(column.Type);
            row[3] = new Mem { Flags = MemFlags.Int, I = column.NotNull ? 1 : 0 };
            row[4] = column.Default == null ? new Mem { Flags = MemFlags.Null } : StringMem(column.Default);
            row[5] = new Mem { Flags = MemFlags.Int, I = column.KeyPosition };
            AddSerializedEphRow(cursor.EphRows!, row);
        }
    }

    private void OpenJsonTableCursor(VdbeCursor cursor, int argumentRegister,
        int argumentCount, bool isTree)
    {
        cursor.ReleaseEphemeralRows();
        var state = cursor.PVCur as JsonTableCursorState;
        if (state == null)
        {
            if (cursor.PVCur is IDisposable disposableState)
                disposableState.Dispose();
            state = new JsonTableCursorState();
            cursor.PVCur = state;
        }

        cursor.IsEphemeral = true;
        cursor.NullRow = false;
        cursor.EphReadIdx = -1;
        cursor.EphScanEnd = int.MaxValue;
        cursor.ARow = null;
        cursor.CacheStatus = uint.MaxValue;

        Mem jsonValue = _v.AMem[argumentRegister];
        string basePath = "$";
        if (argumentCount >= 2)
        {
            Mem path = _v.AMem[argumentRegister + 1];
            if ((path.Flags & MemFlags.Str) != 0 && path.Z != null)
                basePath = Utf8Cache.GetOrCreate(path.Z, 0, path.N);
        }

        bool opened;
        if ((jsonValue.Flags & MemFlags.Str) != 0 && jsonValue.Z != null)
        {
            opened = state.TryOpen(jsonValue.Z, jsonValue.N, basePath, isTree);
            if (!opened && !SatsaviDB.Functions.JsonFunctions.IsWellFormedJson(jsonValue.Z.AsSpan(0, jsonValue.N)))
            {
                if (!SatsaviDB.Functions.Json5Text.TryConvert(jsonValue.Z.AsSpan(0, jsonValue.N), out byte[] converted))
                    throw new SatsaviException("malformed JSON", ResultCode.Error);
                opened = state.TryOpen(converted, converted.Length,
                    jsonValue.Z.AsSpan(0, jsonValue.N), basePath, isTree);
            }
        }
        else
        {
            string? json = MemAsJsonText(in jsonValue);
            opened = json != null && state.TryOpen(json, basePath, isTree);
        }

        if (!opened)
            cursor.NullRow = true;
    }

    private string? MemAsJsonText(in Mem value)
    {
        if ((value.Flags & MemFlags.Str) != 0 && value.Z != null)
            return Utf8Cache.GetOrCreate(value.Z, 0, value.N);
        if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return value.I.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if ((value.Flags & MemFlags.Real) != 0)
            return value.R.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    private static bool IsJsonTableFunction(string name)
        => SqlIdentifier.Equals(name, "json_each") ||
           SqlIdentifier.Equals(name, "json_tree") ||
           SqlIdentifier.Equals(name, "jsonb_each") ||
           SqlIdentifier.Equals(name, "jsonb_tree");

    private static void ResetMaterializedTableCursor(VdbeCursor cursor)
    {
        cursor.IsEphemeral = true;
        cursor.NullRow = false;
        if (cursor.EphRows == null)
            cursor.EphRows = EphemeralRowListPool.Rent();
        if (cursor.EphRows is EphemeralRowList pooledRows) pooledRows.Reset();
        else cursor.EphRows.Clear();
        cursor.EphRowFingerprints?.Clear();
        EphemeralSetPool.Return(cursor.EphValueSet as EphemeralStringSet);
        cursor.EphValueSet = null;
        EphemeralRowFingerprintSetPool.Return(
            cursor.EphFingerprintSet as EphemeralRowFingerprintSet);
        cursor.EphFingerprintSet = null;
        cursor.EphReadIdx = -1;
        cursor.EphScanEnd = int.MaxValue;
        cursor.ARow = null;
        cursor.CacheStatus = uint.MaxValue;
    }

    private void AddSeriesRow(VdbeCursor cursor, Mem[] row, long value)
    {
        row[0].I = value;
        AddSerializedEphRow(cursor.EphRows!, row);
    }
}
