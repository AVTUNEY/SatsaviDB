using SatsaviDB.Compiler;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Statistics;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal void AnalyzeSchema(string schemaName)
    {
        RefreshIndexStatistics(schemaName);
        RefreshTableStatistics(schemaName);
        PersistStatistics(schemaName);
    }

    internal void RefreshIndexStatistics(string schemaName)
    {
        foreach (var index in Schema.IndexesInSchema(schemaName).ToArray())
            EnsurePersistentIndexCurrent(index);
        Schema.RefreshStatistics(schemaName);
    }

    internal void RefreshTableStatistics(string schemaName = "main")
    {
        BTree? btree = BtreeForSchema(schemaName);
        if (btree == null) return;

        foreach (var table in Schema.Tables)
        {
            if (!SqlIdentifier.Equals(table.Schema, schemaName) || !HasTableStatistics(table))
                continue;
            table.Statistics = new TableStatistics(table.Name) { RowCount = CountTableRows(btree, table) };
        }
    }

    private static bool HasTableStatistics(TableInfo table)
        => table.RootPage > 0 && !table.IsView && !table.IsFts5 && !table.IsRTree && !table.IsFts5Vocab &&
            !SqlIdentifier.Equals(table.Name, SchemaTableNames.Master) &&
            !SqlIdentifier.Equals(table.Name, SchemaTableNames.TempMaster) &&
            !SqlIdentifier.Equals(table.Name, SchemaTableNames.StatTable1);

    private static long CountTableRows(BTree btree, TableInfo table)
    {
        var openRc = btree.OpenCursor(out var cur, (uint)table.RootPage, wrFlag: false, keyInfo: null);
        if (openRc != ResultCode.OK || cur == null)
            throw new SatsaviException($"Cannot analyze table '{table.Name}'.", openRc);

        long rowCount = 0;
        try
        {
            var rc = cur.First(out int empty);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot position table '{table.Name}' for ANALYZE.", rc);
            while (empty == 0 && !cur.Eof())
            {
                rowCount++;
                rc = cur.Next(0);
                if (rc != ResultCode.OK)
                    throw new SatsaviException($"Cannot scan table '{table.Name}' for ANALYZE.", rc);
            }
        }
        finally
        {
            cur.Close();
        }
        return rowCount;
    }

    private void PersistStatistics(string schemaName)
    {
        var records = CollectStatisticsRecords(schemaName);
        string statTable = StatisticsTableName(schemaName);
        ExecuteStatisticsNonQuery(
            $"CREATE TABLE IF NOT EXISTS {statTable}(" +
            "id INTEGER PRIMARY KEY, stat_key TEXT, row_count INTEGER, distinct_counts TEXT)");
        ExecuteStatisticsNonQuery($"DELETE FROM {statTable}");

        using var insert = CreateCommand();
        insert.BypassOperationLease = true;
        insert.CommandText = $"INSERT INTO {statTable} VALUES (?1, ?2, ?3, ?4)";
        insert.Prepare();
        var id = insert.Parameters.AddWithValue("?1", 0L);
        var key = insert.Parameters.AddWithValue("?2", string.Empty);
        var rowCount = insert.Parameters.AddWithValue("?3", 0L);
        var distinct = insert.Parameters.AddWithValue("?4", string.Empty);
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            id.SetInt64(i + 1);
            key.SetText(record.Key);
            rowCount.SetInt64(record.Rows);
            distinct.SetText(record.Distinct);
            insert.ExecuteNonQuery();
        }
        LoadPersistedStatistics(schemaName);
    }

    private static string StatisticsTableName(string schemaName)
        => QuoteIdentifier(schemaName) + "." + SchemaTableNames.StatTable1;

    private static string StatisticsIndexName(IndexInfo index)
        => DatabaseSchema.IsMainSchema(index.Schema) ? index.Name : CatalogWriter.NameOf(index);

    private List<(string Key, long Rows, string Distinct)> CollectStatisticsRecords(string schemaName)
    {
        var records = new List<(string Key, long Rows, string Distinct)>();
        foreach (var table in Schema.Tables)
        {
            if (!SqlIdentifier.Equals(table.Schema, schemaName) || table.Statistics == null ||
                SqlIdentifier.Equals(table.Name, SchemaTableNames.Master) ||
                SqlIdentifier.Equals(table.Name, SchemaTableNames.TempMaster) ||
                SqlIdentifier.Equals(table.Name, SchemaTableNames.StatTable1))
                continue;
            records.Add(("table:" + table.Name, table.Statistics.RowCount, string.Empty));
        }
        foreach (var index in Schema.IndexesInSchema(schemaName))
        {
            if (index.Statistics == null) continue;
            records.Add(("index:" + StatisticsIndexName(index), index.Statistics.RowCount,
                string.Join(',', index.Statistics.DistinctPrefixCounts)));
        }
        return records;
    }

    private void ExecuteStatisticsNonQuery(string sql)
    {
        using var command = new SatsaviCommand
        {
            Connection = this,
            CommandText = sql,
            BypassOperationLease = true,
        };
        command.ExecuteNonQuery();
    }

    private void LoadPersistedStatistics(string schemaName = "main")
    {
        if (Schema.FindTable(SchemaTableNames.StatTable1, schemaName) == null) return;

        bool loaded = false;
        using var command = CreateCommand();
        command.BypassOperationLease = true;
        command.CommandText =
            $"SELECT stat_key, row_count, distinct_counts FROM {StatisticsTableName(schemaName)}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string statKey = reader.GetString(0) ?? string.Empty;
            long rows = reader.GetInt64(1);
            string distinctText = reader.IsDBNull(2)
                ? string.Empty
                : reader.GetString(2) ?? string.Empty;
            if (statKey.StartsWith("table:", StringComparison.Ordinal))
            {
                var table = Schema.FindTable(statKey[6..], schemaName);
                if (table == null) continue;
                table.Statistics = new TableStatistics(table.Name) { RowCount = rows };
                loaded = true;
            }
            else if (statKey.StartsWith("index:", StringComparison.Ordinal))
            {
                var index = Schema.FindIndex(statKey[6..], schemaName);
                if (index == null) continue;
                long[] distinctCounts = distinctText.Length == 0
                    ? Array.Empty<long>()
                    : distinctText.Split(',')
                        .Select(static value => long.Parse(
                            value, System.Globalization.CultureInfo.InvariantCulture))
                        .ToArray();
                index.Statistics = new IndexStatistics
                {
                    RowCount = rows,
                    DistinctPrefixCounts = distinctCounts,
                };
                loaded = true;
            }
        }
        if (loaded) Schema.MarkStatisticsLoaded();
    }
}
