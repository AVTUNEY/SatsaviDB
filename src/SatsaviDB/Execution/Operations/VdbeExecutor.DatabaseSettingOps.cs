using System.Text;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteSetDatabaseFlag(in VdbeOp op)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        bool value = op.P1 != 0;
        switch (op.P4.Z ?? "")
        {
            case "vdbe_trace": connection.VdbeTrace = value; break;
            case "vdbe_listing": connection.VdbeListing = value; break;
            case "query_only": connection.QueryOnly = value; break;
            case "parser_trace": connection.ParserTrace = value; break;
            case "case_sensitive_like": connection.CaseSensitiveLike = value; break;
            case "writable_schema": connection.WritableSchema = value; break;
            case "recursive_triggers": connection.SetRecursiveTriggers(value); break;
            case "read_uncommitted": connection.ReadUncommitted = value; break;
            case "defer_foreign_keys": connection.DeferForeignKeys = value; break;
            case "foreign_keys": connection.SetForeignKeysEnabled(value); break;
        }
    }

    private void ExecuteGetDatabaseFlag(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        bool value = (op.P4.Z ?? "") switch
        {
            "vdbe_trace" => connection.VdbeTrace,
            "vdbe_listing" => connection.VdbeListing,
            "query_only" => connection.QueryOnly,
            "parser_trace" => connection.ParserTrace,
            "case_sensitive_like" => connection.CaseSensitiveLike,
            "writable_schema" => connection.WritableSchema,
            "recursive_triggers" => connection.RecursiveTriggers,
            "read_uncommitted" => connection.ReadUncommitted,
            "defer_foreign_keys" => connection.DeferForeignKeys,
            "foreign_keys" => connection.Schema.ForeignKeysEnabled,
            _ => false,
        };
        registers[op.P2].SetInt64(value ? 1 : 0);
    }

    private void ExecuteSetDatabaseInteger(in VdbeOp op)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        switch (op.P4.Z ?? "")
        {
            case "auto_vacuum": connection.AutoVacuum = op.P1; break;
            case "wal_autocheckpoint": connection.WalAutoCheckpoint = op.P1; break;
            case "busy_timeout": connection.BusyTimeout = op.P1; break;
            case "synchronous": connection.Synchronous = op.P1; break;
        }
    }

    private void ExecuteGetDatabaseInteger(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        int value = (op.P4.Z ?? "") switch
        {
            "auto_vacuum" => connection.AutoVacuum,
            "wal_autocheckpoint" => connection.WalAutoCheckpoint,
            "busy_timeout" => connection.BusyTimeout,
            "synchronous" => connection.Synchronous,
            "cache_size" => connection.Btree?.GetCacheSize() ?? 0,
            _ => 0,
        };
        registers[op.P2].SetInt64(value);
    }

    private void ExecuteSetDatabaseString(in VdbeOp op)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        string setting = op.P4.Z ?? "";
        int separator = setting.IndexOf("|||", StringComparison.Ordinal);
        ReadOnlySpan<char> name = separator >= 0
            ? setting.AsSpan(0, separator)
            : setting.AsSpan();
        ReadOnlySpan<char> value = separator >= 0
            ? setting.AsSpan(separator + 3)
            : ReadOnlySpan<char>.Empty;
        switch (name)
        {
            case "locking_mode": connection.LockingMode = value.ToString().ToLowerInvariant(); break;
            case "encoding": connection.Encoding = value.ToString().ToUpperInvariant(); break;
        }
    }

    private void ExecuteGetDatabaseString(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        string value = (op.P4.Z ?? "") switch
        {
            "locking_mode" => connection.LockingMode,
            "encoding" => connection.Encoding,
            _ => "",
        };
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        registers[op.P2].SetString(bytes, bytes.Length);
    }
}
