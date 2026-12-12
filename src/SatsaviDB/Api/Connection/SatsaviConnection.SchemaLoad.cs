using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private readonly record struct CatalogRow(string Type, string Name, int RootPage, string Sql);

    private void LoadSchema()
    {
        var schemaStrings = new SchemaStringCache();
        Schema.AddTable(new TableInfo
        {
            Name = "satsavi_master",
            Schema = "main",
            RootPage = 1,
            Columns =
            {
                new ColumnInfo { Name = "type",     TypeName = "TEXT",    Index = 0 },
                new ColumnInfo { Name = "name",     TypeName = "TEXT",    Index = 1 },
                new ColumnInfo { Name = "tbl_name", TypeName = "TEXT",    Index = 2 },
                new ColumnInfo { Name = "rootpage", TypeName = "INTEGER", Index = 3 },
                new ColumnInfo { Name = "sql",      TypeName = "TEXT",    Index = 4 },
            },
        });

        var indexRows = new List<CatalogRow>();
        var viewRows = new List<CatalogRow>();
        var triggerRows = new List<CatalogRow>();
        var autoIndexes = new List<IndexInfo>();
        var catalogRows = ReadCatalogRows();
        var integerPrimaryKeyRuleTables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in catalogRows)
        {
            if (string.Equals(row.Type, CatalogWriter.RowidRuleRowType, StringComparison.Ordinal))
                integerPrimaryKeyRuleTables.Add(row.Name);
        }

        foreach (var row in catalogRows)
        {
            if (string.Equals(row.Type, "table", StringComparison.OrdinalIgnoreCase))
            {
                var rowidRule = integerPrimaryKeyRuleTables.Contains(row.Name)
                    ? RowidAliasRule.IntegerPrimaryKey
                    : RowidAliasRule.LegacyIntegerPrefix;
                LoadTableRow(row, rowidRule, ref schemaStrings, autoIndexes);
            }
            else if (string.Equals(row.Type, "index", StringComparison.OrdinalIgnoreCase))
                indexRows.Add(row);
            else if (string.Equals(row.Type, "view", StringComparison.OrdinalIgnoreCase))
                viewRows.Add(row);
            else if (string.Equals(row.Type, "trigger", StringComparison.OrdinalIgnoreCase))
                triggerRows.Add(row);
        }

        foreach (var row in indexRows)
            LoadIndexRow(row);
        foreach (var index in autoIndexes)
        {
            if (Schema.FindIndex(index.Name) != null)
                continue;
            Schema.AddIndex(index);
            RebuildSimpleIndexEntries(index);
        }

        foreach (var row in viewRows)
            LoadViewRow(row);
        foreach (var row in triggerRows)
            LoadTriggerRow(row);
    }

    private List<CatalogRow> ReadCatalogRows()
    {
        var rows = new List<CatalogRow>();
        using var cmd = new SatsaviCommand { Connection = this, BypassOperationLease = true };
        cmd.CommandText = "SELECT type, name, tbl_name, rootpage, sql FROM satsavi_master";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string? type = reader.IsDBNull(0) ? null : reader.GetString(0);
            string? name = reader.IsDBNull(1) ? null : reader.GetString(1);
            long rootPage = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
            string? sql = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (type == null || name == null || sql == null)
                continue;
            if (rootPage < 0 || rootPage > int.MaxValue)
                throw new SatsaviException(
                    $"Malformed schema row for {type} '{name}': invalid root page {rootPage}.", ResultCode.Corrupt);
            rows.Add(new CatalogRow(type, name, (int)rootPage, sql));
        }

        return rows;
    }

    private void LoadTableRow(CatalogRow row, RowidAliasRule rowidRule, ref SchemaStringCache schemaStrings,
        List<IndexInfo> autoIndexes)
    {
        if (Schema.FindTable(row.Name) != null)
            throw new SatsaviException($"Malformed schema: duplicate table '{row.Name}'.", ResultCode.Corrupt);

        if (IsVirtualTableSql(row.Sql))
        {
            var virtualTable = ParseCreateVirtualTable(row.Sql, row.Name)
                ?? throw new SatsaviException($"Malformed schema row for table '{row.Name}'.", ResultCode.Corrupt);
            AddLoadedTable(virtualTable, row.Name);
            return;
        }

        if (row.RootPage <= 0)
            throw new SatsaviException(
                $"Malformed schema row for table '{row.Name}': invalid root page {row.RootPage}.", ResultCode.Corrupt);

        TableInfo? table = null;
        if (rowidRule == RowidAliasRule.LegacyIntegerPrefix &&
            TryParseSimpleCreateTable(row.Sql, row.Name, row.RootPage, ref schemaStrings, out table))
            SchemaObjectFactory.MarkLegacyRowidAlias(table!);
        if (table == null || SchemaObjectFactory.NeedsPrimaryKeyIndex(table))
            table = ParseCreateTable(row.Sql, row.Name, row.RootPage, rowidRule, autoIndexes);
        if (table == null)
            throw new SatsaviException($"Malformed schema row for table '{row.Name}'.", ResultCode.Corrupt);
        table.Sql = row.Sql;
        AddLoadedTable(table, row.Name);
    }

    private void AddLoadedTable(TableInfo table, string catalogName)
    {
        if (!string.Equals(table.Name, catalogName, StringComparison.Ordinal))
            table.CatalogName = catalogName;
        Schema.AddTable(table);
    }

    private void LoadIndexRow(CatalogRow row)
    {
        var idx = ParseCreateIndex(row.Sql, row.Name, row.RootPage);
        if (idx == null)
            throw new SatsaviException($"Malformed schema row for index '{row.Name}'.", ResultCode.Corrupt);
        if (Schema.FindIndex(idx.Name) != null)
            throw new SatsaviException($"Malformed schema: duplicate index '{idx.Name}'.", ResultCode.Corrupt);
        idx.Sql = row.Sql;
        if (!string.Equals(idx.Name, row.Name, StringComparison.Ordinal))
            idx.CatalogName = row.Name;
        Schema.AddIndex(idx);
        if (idx.RootPage > 0)
            idx.MarkStorageStale();
        else if (CanRebuildSimpleIndex(idx))
            RebuildSimpleIndexEntries(idx);
        else
            Schema.DropIndex(idx.Name);
    }

    private void LoadViewRow(CatalogRow row)
    {
        TableInfo? view = null;
        try
        {
            if (new Parser(row.Sql, _stringPool, ResourceLimits).ParseOne() is CreateTableStmt { IsView: true } definition)
                view = SchemaObjectFactory.CreateTable(definition, Schema, row.Sql);
        }
        catch (Exception exception) when (exception is SatsaviParseException or SatsaviException)
        {
            view = null;
        }

        if (view == null)
            return;
        if (Schema.FindTable(view.Name) != null)
            throw new SatsaviException($"Malformed schema: duplicate table '{row.Name}'.", ResultCode.Corrupt);
        view.RootPage = 0;
        AddLoadedTable(view, row.Name);
    }

    private void LoadTriggerRow(CatalogRow row)
    {
        CreateTriggerStmt? definition;
        try
        {
            definition = new Parser(row.Sql, _stringPool, ResourceLimits).ParseOne() as CreateTriggerStmt;
        }
        catch (SatsaviParseException)
        {
            definition = null;
        }

        if (definition == null)
            throw new SatsaviException($"Malformed schema row for trigger '{row.Name}'.", ResultCode.Corrupt);
        var table = Schema.FindTable(definition.Table, definition.Schema ?? "main")
            ?? throw new SatsaviException(
                $"Malformed schema row for trigger '{row.Name}': table '{definition.Table}' does not exist.",
                ResultCode.Corrupt);
        if (Schema.FindTrigger(definition.Name) != null)
            throw new SatsaviException($"Malformed schema: duplicate trigger '{row.Name}'.", ResultCode.Corrupt);

        var trigger = SchemaObjectFactory.CreateTrigger(definition, row.Sql);
        trigger.Table = table.Name;
        if (!string.Equals(trigger.Name, row.Name, StringComparison.Ordinal))
            trigger.CatalogName = row.Name;
        Schema.AddTrigger(trigger);
    }

    private static bool IsVirtualTableSql(string sql)
    {
        var tokenizer = new Tokenizer(sql);
        return tokenizer.Next().Type == TokenType.Create && tokenizer.Next().Type == TokenType.Virtual2;
    }

    private TableInfo? ParseCreateVirtualTable(string sql, string name)
    {
        try
        {
            if (new Parser(sql, _stringPool, ResourceLimits).ParseOne() is not CreateVirtualTableStmt definition)
                return null;
            var table = SchemaObjectFactory.CreateVirtualTable(definition, sql);
            if (table?.IsFts5 == true)
                table.FtsIndexStale = true;
            return table;
        }
        catch (SatsaviParseException)
        {
            return null;
        }
    }

    private IndexInfo? ParseCreateIndex(string sql, string name, int rootPage)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateIndexStmt ci) return null;

            var table = Schema.FindTable(ci.Table, ci.Schema ?? "main");
            if (table == null)
                throw new SatsaviException($"Malformed schema row for index '{name}': table '{ci.Table}' does not exist.", ResultCode.Corrupt);

            var idx = new IndexInfo
            {
                Name = ci.Index.Length > 0 ? ci.Index : name,
                TableName = table.Name,
                TableRootPage = table.RootPage,
                RootPage = rootPage,
                Unique = ci.Unique,
            };
            DdlCompiler.ApplyIndexDefinition(idx, ci, table);
            return idx;
        }
        catch (Exception exception) when (exception is SatsaviParseException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private TableInfo? ParseCreateTable(string sql, string name, int rootPage, RowidAliasRule rowidRule,
        List<IndexInfo> autoIndexes)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateTableStmt ct || ct.IsView) return null;

            var ti = SchemaObjectFactory.CreateTable(ct, Schema, sql, rowidRule);
            if (ti.Name.Length == 0)
                ti.Name = name;
            ti.Schema = ct.Schema ?? "main";
            ti.RootPage = rootPage;
            autoIndexes.AddRange(SchemaObjectFactory.CreateAutoIndexes(ct, ti, requireColumns: false));
            return ti;
        }
        catch (Exception exception) when (exception is SatsaviParseException or SatsaviException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    internal TableInfo? FindFtsTable(string name)
    {
        var table = Schema.FindTable(name);
        if (table != null)
            EnsureFtsIndexCurrent(table);
        return table;
    }

    internal void EnsureFtsIndexCurrent(TableInfo table)
    {
        if (!table.IsFts5 || (!table.FtsIndexStale && table.FtsIndex != null))
            return;

        var index = new FtsIndex
        {
            ContentColumns = table.FtsIndex?.ContentColumns ?? new List<string>(),
            ContentTable = table.FtsContentTable,
        };
        var content = table.FtsContentTable != null ? Schema.FindTable(table.FtsContentTable) : null;
        if (content != null && content.RootPage > 0 && _btree != null)
            LoadFtsContent(index, (uint)content.RootPage, table.Name);
        table.FtsIndex = index;
        table.FtsIndexStale = false;
        InvalidateFtsCaches();
    }

    private void LoadFtsContent(FtsIndex index, uint rootPage, string tableName)
    {
        var rc = _btree!.OpenCursor(out var cursor, rootPage, wrFlag: false, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null)
            throw new SatsaviException($"Cannot read full-text content of '{tableName}'.", rc);
        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot read full-text content of '{tableName}'.", rc);
            while (empty == 0 && !cursor.Eof())
            {
                uint size = cursor.PayloadSize();
                byte[] payload = size == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>((int)size);
                if (size > 0)
                {
                    rc = cursor.Payload(0, size, payload);
                    if (rc != ResultCode.OK)
                        throw new SatsaviException($"Cannot read full-text content of '{tableName}'.", rc);
                }

                index.Index(cursor.IntegerKey(), VdbeExecutor.DecodeRecordStrings(payload));
                rc = cursor.Next(0);
                if (rc != ResultCode.OK)
                    throw new SatsaviException($"Cannot read full-text content of '{tableName}'.", rc);
            }
        }
        finally
        {
            cursor.Close();
        }
    }

    internal void MarkFtsIndexesStale()
    {
        foreach (var table in Schema.AllTables())
        {
            if (table.IsFts5)
                table.FtsIndexStale = true;
        }
    }
}
