using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SatsaviDB;

namespace SatsaviDB.Desktop;

internal sealed record ColumnSchema(string Name, string? TypeName, bool NotNull, bool PrimaryKey);

internal sealed record ForeignKeySchema(string FromColumn, string ParentTable, string? ParentColumn);

internal sealed record TableSchema(string Name, IReadOnlyList<ColumnSchema> Columns, IReadOnlyList<ForeignKeySchema> ForeignKeys)
{
    public int ColumnIndex(string? name)
    {
        for (int i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    public int PrimaryKeyIndex
    {
        get
        {
            for (int i = 0; i < Columns.Count; i++)
            {
                if (Columns[i].PrimaryKey)
                    return i;
            }
            return -1;
        }
    }
}

internal sealed class SchemaSnapshot
{
    public static readonly SchemaSnapshot Empty = new([]);

    private SchemaSnapshot(IReadOnlyList<TableSchema> tables) => Tables = tables;

    public IReadOnlyList<TableSchema> Tables { get; }

    public TableSchema? FindTable(string name) =>
        Tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public static SchemaSnapshot Read(SatsaviConnection connection, CancellationToken cancellationToken)
    {
        var tables = new List<TableSchema>();
        foreach (string name in ReadTableNames(connection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            tables.Add(new TableSchema(name, ReadColumns(connection, name), ReadForeignKeys(connection, name)));
        }
        return new SchemaSnapshot(tables);
    }

    public static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    private static List<string> ReadTableNames(SatsaviConnection connection)
    {
        var names = new List<string>();
        using var command = connection.CreateCommand("SELECT name FROM satsavi_master WHERE type = 'table';");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? name = reader.IsDBNull(0) ? null : reader.GetString(0);
            if (!string.IsNullOrEmpty(name) && !name.StartsWith("satsavi_", StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    private static List<ColumnSchema> ReadColumns(SatsaviConnection connection, string table)
    {
        var columns = new List<ColumnSchema>();
        using var command = connection.CreateCommand($"PRAGMA table_info({QuoteIdentifier(table)});");
        using var reader = command.ExecuteReader();
        int name = reader.GetOrdinal("name");
        int type = reader.GetOrdinal("type");
        int notNull = reader.GetOrdinal("notnull");
        int primaryKey = reader.GetOrdinal("pk");
        while (reader.Read())
        {
            string? typeName = reader.IsDBNull(type) ? null : reader.GetString(type);
            columns.Add(new ColumnSchema(
                reader.GetString(name) ?? "",
                string.IsNullOrEmpty(typeName) ? null : typeName,
                !reader.IsDBNull(notNull) && reader.GetInt64(notNull) != 0,
                !reader.IsDBNull(primaryKey) && reader.GetInt64(primaryKey) != 0));
        }
        return columns;
    }

    private static List<ForeignKeySchema> ReadForeignKeys(SatsaviConnection connection, string table)
    {
        var foreignKeys = new List<ForeignKeySchema>();
        using var command = connection.CreateCommand($"PRAGMA foreign_key_list({QuoteIdentifier(table)});");
        using var reader = command.ExecuteReader();
        int parent = reader.GetOrdinal("table");
        int from = reader.GetOrdinal("from");
        int to = reader.GetOrdinal("to");
        while (reader.Read())
        {
            foreignKeys.Add(new ForeignKeySchema(
                reader.GetString(from) ?? "",
                reader.GetString(parent) ?? "",
                reader.IsDBNull(to) ? null : reader.GetString(to)));
        }
        return foreignKeys;
    }
}
