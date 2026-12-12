using System.Globalization;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private const int MaxRowidAliasIntegrityErrors = 100;

    internal void AppendRowidAliasIntegrityErrors(StringBuilder errors)
    {
        if (_btree == null)
            return;

        int reported = 0;
        foreach (var table in Schema.AllTables())
        {
            if (table.RootPage <= 0 || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab ||
                !SqlIdentifier.Equals(table.Schema, "main"))
                continue;
            int alias = SchemaObjectFactory.RowidAliasColumn(table);
            if (alias < 0)
                continue;
            reported = AppendRowidAliasMismatches(table, alias, errors, reported);
            if (reported >= MaxRowidAliasIntegrityErrors)
                return;
        }
    }

    private int AppendRowidAliasMismatches(TableInfo table, int alias, StringBuilder errors, int reported)
    {
        var rc = _btree!.OpenCursor(out var cursor, (uint)table.RootPage, wrFlag: false, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null)
            return reported;

        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK || empty != 0)
                return reported;

            while (!cursor.Eof() && reported < MaxRowidAliasIntegrityErrors)
            {
                long rowid = cursor.IntegerKey();
                uint size = cursor.PayloadSize();
                if (size > 0 && size <= int.MaxValue)
                {
                    byte[] payload = GC.AllocateUninitializedArray<byte>((int)size);
                    if (cursor.Payload(0, size, payload) == ResultCode.OK)
                    {
                        Mem[] fields = PersistentIndexStore.DecodeRecord(payload);
                        if (alias < fields.Length && !StoresRowid(fields[alias], rowid))
                        {
                            AppendIntegrityError(errors,
                                $"rowid {rowid} of table {table.Name}: INTEGER PRIMARY KEY column " +
                                $"{table.Columns[alias].Name} stores {FormatStoredValue(fields[alias])}");
                            reported++;
                        }
                    }
                }

                if (cursor.Next(0) != ResultCode.OK)
                    break;
            }
        }
        finally
        {
            cursor.Close();
        }

        return reported;
    }

    private static bool StoresRowid(in Mem value, long rowid)
    {
        if ((value.Flags & MemFlags.Null) != 0)
            return true;
        return (value.Flags & MemFlags.Int) != 0 && value.I == rowid;
    }

    private static string FormatStoredValue(in Mem value)
    {
        if ((value.Flags & MemFlags.Int) != 0)
            return value.I.ToString(CultureInfo.InvariantCulture);
        if ((value.Flags & MemFlags.Real) != 0)
            return value.R.ToString("R", CultureInfo.InvariantCulture);
        if ((value.Flags & MemFlags.Str) != 0 && value.Z != null)
            return "'" + System.Text.Encoding.UTF8.GetString(value.Z, 0, value.N) + "'";
        if ((value.Flags & MemFlags.Blob) != 0 && value.Z != null)
            return "x'" + Convert.ToHexString(value.Z, 0, value.N) + "'";
        return "NULL";
    }
}
