using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private readonly record struct CatalogRow(string Type, string Name, int RootPage, string Sql);

    private void AddCatalogTables(string schemaName)
    {
        Schema.AddTable(CatalogTable(SchemaTableNames.Master, schemaName));
        if (DdlCompiler.IsTempSchema(schemaName))
            Schema.AddTable(CatalogTable(SchemaTableNames.TempMaster, schemaName));
    }

    private static TableInfo CatalogTable(string name, string schemaName)
        => new()
        {
            Name = name,
            Schema = schemaName,
            RootPage = 1,
            Columns =
            {
                new ColumnInfo { Name = "type",     TypeName = "TEXT",    Index = 0 },
                new ColumnInfo { Name = "name",     TypeName = "TEXT",    Index = 1 },
                new ColumnInfo { Name = "tbl_name", TypeName = "TEXT",    Index = 2 },
                new ColumnInfo { Name = "rootpage", TypeName = "INTEGER", Index = 3 },
                new ColumnInfo { Name = "sql",      TypeName = "TEXT",    Index = 4 },
            },
        };

    private void LoadSchema(string schemaName = "main")
    {
        var schemaStrings = new SchemaStringCache();
        AddCatalogTables(schemaName);

        var indexRows = new List<CatalogRow>();
        var viewRows = new List<CatalogRow>();
        var triggerRows = new List<CatalogRow>();
        var autoIndexes = new List<IndexInfo>();
        var catalogRows = ReadCatalogRows(schemaName);
        Schema.SetIndexKeyOrder(schemaName, ReadIndexKeyOrder(schemaName));
        var integerPrimaryKeyRuleTables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in catalogRows)
        {
            if (string.Equals(row.Type, CatalogWriter.RowidRuleRowType, StringComparison.Ordinal))
                integerPrimaryKeyRuleTables.Add(row.Name);
        }

        foreach (var row in catalogRows)
        {
            if (SqlIdentifier.Equals(row.Type, "table"))
            {
                var rowidRule = integerPrimaryKeyRuleTables.Contains(row.Name)
                    ? RowidAliasRule.IntegerPrimaryKey
                    : RowidAliasRule.LegacyIntegerPrefix;
                LoadTableRow(row, schemaName, rowidRule, ref schemaStrings, autoIndexes);
            }
            else if (SqlIdentifier.Equals(row.Type, "index"))
                indexRows.Add(row);
            else if (SqlIdentifier.Equals(row.Type, "view"))
                viewRows.Add(row);
            else if (SqlIdentifier.Equals(row.Type, "trigger"))
                triggerRows.Add(row);
        }

        foreach (var row in indexRows)
            LoadIndexRow(row, schemaName);
        foreach (var index in autoIndexes)
        {
            if (Schema.FindIndex(index.Name) != null)
                continue;
            Schema.AddIndex(index);
            RebuildSimpleIndexEntries(index);
        }

        foreach (var row in viewRows)
            LoadViewRow(row, schemaName);
        foreach (var row in triggerRows)
            LoadTriggerRow(row, schemaName);
    }

    private IndexKeyOrder ReadIndexKeyOrder(string schemaName)
    {
        BTree? btree = BtreeForSchema(schemaName);
        if (btree == null || btree.ReadSchemaFormat(out uint schemaFormat) != ResultCode.OK)
            return IndexKeyOrder.Legacy;
        return IndexKeyOrders.ForSchemaFormat(schemaFormat);
    }

    private List<CatalogRow> ReadCatalogRows(string schemaName)
    {
        var rows = new List<CatalogRow>();
        using var cmd = new SatsaviCommand { Connection = this, BypassOperationLease = true };
        cmd.CommandText = DatabaseSchema.IsMainSchema(schemaName)
            ? _attachedDatabases.Count == 0
                ? "SELECT type, name, tbl_name, rootpage, sql FROM satsavi_master"
                : "SELECT type, name, tbl_name, rootpage, sql FROM main.satsavi_master"
            : $"SELECT type, name, tbl_name, rootpage, sql FROM {QuoteIdentifier(schemaName)}.satsavi_master";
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

    private void LoadTableRow(CatalogRow row, string schemaName, RowidAliasRule rowidRule,
        ref SchemaStringCache schemaStrings,
        List<IndexInfo> autoIndexes)
    {
        if (Schema.FindTable(row.Name, schemaName) != null)
            throw new SatsaviException($"Malformed schema: duplicate table '{row.Name}'.", ResultCode.Corrupt);

        if (IsVirtualTableSql(row.Sql))
        {
            if (!DatabaseSchema.IsMainSchema(schemaName))
                throw new SatsaviException(
                    $"virtual table '{row.Name}' in attached database {schemaName} is not supported", ResultCode.Error);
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
            table = ParseCreateTable(row.Sql, row.Name, row.RootPage, schemaName, rowidRule, autoIndexes);
        if (table == null)
            throw new SatsaviException($"Malformed schema row for table '{row.Name}'.", ResultCode.Corrupt);
        table.Sql = row.Sql;
        table.Schema = schemaName;
        AddLoadedTable(table, row.Name);
    }

    private void AddLoadedTable(TableInfo table, string catalogName)
    {
        if (!string.Equals(table.Name, catalogName, StringComparison.Ordinal))
            table.CatalogName = catalogName;
        Schema.AddTable(table);
    }

    private void LoadIndexRow(CatalogRow row, string schemaName)
    {
        var idx = ParseCreateIndex(row.Sql, row.Name, row.RootPage, schemaName);
        if (idx == null)
            throw new SatsaviException($"Malformed schema row for index '{row.Name}'.", ResultCode.Corrupt);
        if (Schema.FindIndex(idx.Name) != null)
            throw new SatsaviException($"Malformed schema: duplicate index '{row.Name}'.", ResultCode.Corrupt);
        idx.Sql = row.Sql;
        if (!string.Equals(idx.Name, DatabaseSchema.QualifiedKey(schemaName, row.Name), StringComparison.Ordinal))
            idx.CatalogName = row.Name;
        Schema.AddIndex(idx);
        if (idx.RootPage > 0)
            idx.MarkStorageStale();
        else if (CanRebuildSimpleIndex(idx))
            RebuildSimpleIndexEntries(idx);
        else
            Schema.DropIndex(idx.Name);
    }

    private void LoadViewRow(CatalogRow row, string schemaName)
    {
        TableInfo? view = null;
        try
        {
            if (new Parser(row.Sql, _stringPool, ResourceLimits).ParseOne() is CreateTableStmt { IsView: true } definition)
            {
                definition.Schema = schemaName;
                view = SchemaObjectFactory.CreateTable(definition, Schema, row.Sql);
            }
        }
        catch (Exception exception) when (exception is SatsaviParseException or SatsaviException)
        {
            view = null;
        }

        if (view == null)
            return;
        if (Schema.FindTable(view.Name, schemaName) != null)
            throw new SatsaviException($"Malformed schema: duplicate table '{row.Name}'.", ResultCode.Corrupt);
        view.RootPage = 0;
        AddLoadedTable(view, row.Name);
    }

    private void LoadTriggerRow(CatalogRow row, string schemaName)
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
        string tableSchema = DdlCompiler.IsTempSchema(schemaName)
            ? definition.TableSchema ?? Schema.SearchSchemaOf(definition.Table) ?? schemaName
            : schemaName;
        var table = Schema.FindTable(definition.Table, tableSchema)
            ?? throw new SatsaviException(
                $"Malformed schema row for trigger '{row.Name}': table '{definition.Table}' does not exist.",
                ResultCode.Corrupt);
        if (Schema.FindTrigger(definition.Name, schemaName) != null)
            throw new SatsaviException($"Malformed schema: duplicate trigger '{row.Name}'.", ResultCode.Corrupt);

        var trigger = SchemaObjectFactory.CreateTrigger(definition, row.Sql, schemaName, table.Schema);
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
            if (table?.ContentTable != null)
                table.ContentCacheStale = true;
            return table;
        }
        catch (SatsaviParseException)
        {
            return null;
        }
    }

    private IndexInfo? ParseCreateIndex(string sql, string name, int rootPage, string schemaName)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateIndexStmt ci) return null;

            var table = Schema.FindTable(ci.Table, schemaName);
            if (table == null)
                throw new SatsaviException($"Malformed schema row for index '{name}': table '{ci.Table}' does not exist.", ResultCode.Corrupt);

            var idx = new IndexInfo
            {
                TableName = table.Name,
                TableRootPage = table.RootPage,
                RootPage = rootPage,
                Unique = ci.Unique,
            };
            idx.AssignName(schemaName, ci.Index.Length > 0 ? ci.Index : name);
            idx.UseKeyOrder(Schema.IndexKeyOrderOf(schemaName));
            DdlCompiler.ApplyIndexDefinition(idx, ci, table);
            return idx;
        }
        catch (Exception exception) when (exception is SatsaviParseException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private TableInfo? ParseCreateTable(string sql, string name, int rootPage, string schemaName,
        RowidAliasRule rowidRule,
        List<IndexInfo> autoIndexes)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateTableStmt ct || ct.IsView) return null;

            ct.Schema = schemaName;
            var ti = SchemaObjectFactory.CreateTable(ct, Schema, sql, rowidRule);
            if (ti.Name.Length == 0)
                ti.Name = name;
            ti.RootPage = rootPage;
            autoIndexes.AddRange(SchemaObjectFactory.CreateAutoIndexes(
                ct, ti, requireColumns: false, Schema.IndexKeyOrderOf(schemaName)));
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
            EnsureVirtualTableCurrent(table);
        return table;
    }

    internal void EnsureVirtualTableCurrent(TableInfo table)
    {
        if (!table.ContentCacheStale || table.ContentTable == null || _btree == null)
            return;

        uint contentRoot = VirtualTableContentRoot(table.ContentTable);
        if (table.IsRTree)
        {
            var index = new RTreeIndex
            {
                IdColumn = table.RTreeIndex!.IdColumn,
                CoordColumns = table.RTreeIndex.CoordColumns,
                ContentTable = table.ContentTable,
            };
            ReadVirtualTableContent(contentRoot, table.Name,
                (rowid, record) => index.StoreRecord(rowid, VdbeExecutor.DecodeRecordDoubles(record)));
            table.RTreeIndex = index;
        }
        else
        {
            var index = new FtsIndex
            {
                ContentColumns = table.FtsIndex!.ContentColumns,
                UnindexedColumns = table.FtsIndex.UnindexedColumns,
                Tokenizer = table.FtsIndex.Tokenizer,
                ContentTable = table.ContentTable,
            };
            ReadVirtualTableContent(contentRoot, table.Name,
                (rowid, record) => index.Index(rowid, VdbeExecutor.DecodeRecordStrings(record), record.ToArray()));
            table.FtsIndex = index;
            InvalidateFtsCaches();
        }

        table.ContentCacheStale = false;
    }

    internal uint VirtualTableContentRoot(string contentTable)
        => Schema.FindTable(contentTable) is { RootPage: > 0 } content
            ? (uint)content.RootPage
            : throw new SatsaviException(
                $"Virtual table content '{contentTable}' is missing.", ResultCode.Corrupt);

    private void ReadVirtualTableContent(uint rootPage, string tableName, Action<long, byte[]> addRow)
    {
        var rc = _btree!.OpenCursor(out var cursor, rootPage, wrFlag: false, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null)
            throw UnreadableVirtualTableContent(tableName, rc);
        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK)
                throw UnreadableVirtualTableContent(tableName, rc);
            while (empty == 0 && !cursor.Eof())
            {
                uint size = cursor.PayloadSize();
                byte[] payload = size == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>((int)size);
                if (size > 0)
                {
                    rc = cursor.Payload(0, size, payload);
                    if (rc != ResultCode.OK)
                        throw UnreadableVirtualTableContent(tableName, rc);
                }

                addRow(cursor.IntegerKey(), payload);
                rc = cursor.Next(0);
                if (rc != ResultCode.OK)
                    throw UnreadableVirtualTableContent(tableName, rc);
            }
        }
        finally
        {
            cursor.Close();
        }
    }

    private static SatsaviException UnreadableVirtualTableContent(string tableName, ResultCode rc)
        => new($"Cannot read the content of virtual table '{tableName}'.", rc);

    internal void MarkVirtualTablesStale()
        => Schema.MarkVirtualTablesStale();
}
