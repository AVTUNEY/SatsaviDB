using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteCreateVirtualTable(in VdbeOp op)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        string[] parts = (op.P4.Z ?? string.Empty).Split("|||");
        if (parts.Length < 2)
            return;

        string tableName = parts[0];
        string moduleName = parts[1];
        var moduleArguments = new List<string>(parts.Length - 2);
        for (int i = 2; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
                moduleArguments.Add(parts[i]);
        }

        var schema = connection.Schema;
        if (schema.FindTable(tableName) != null)
            return;

        switch (moduleName)
        {
            case "fts5":
                CreateFtsTable(schema, tableName, moduleArguments);
                break;
            case "fts5vocab":
                CreateFtsVocabularyTable(schema, tableName, moduleArguments);
                break;
            case "rtree":
            case "rtree_i32":
                CreateRTreeTable(schema, tableName, moduleArguments);
                break;
        }
    }

    private static void CreateFtsTable(DatabaseSchema schema, string tableName, List<string> moduleArguments)
    {
        var columns = new List<string>(moduleArguments.Count);
        foreach (string argument in moduleArguments)
        {
            if (argument.Contains('='))
                continue;
            string column = argument.Trim().Trim('\'', '"');
            if (column.Length > 0)
                columns.Add(column);
        }

        var table = new TableInfo { Name = tableName, IsFts5 = true };
        table.Columns.Add(new ColumnInfo { Name = tableName, TypeName = "TEXT" });
        foreach (string column in columns)
            table.Columns.Add(new ColumnInfo { Name = column, TypeName = "TEXT" });
        table.FtsIndex = new FtsIndex { ContentColumns = columns };
        schema.AddTable(table);
    }

    private static void CreateFtsVocabularyTable(
        DatabaseSchema schema,
        string tableName,
        List<string> moduleArguments)
    {
        string source = moduleArguments.Count > 0
            ? moduleArguments[0].Trim().Trim('\'', '"')
            : string.Empty;
        var table = new TableInfo
        {
            Name = tableName,
            IsFts5Vocab = true,
            Fts5VocabSource = source,
        };
        table.Columns.Add(new ColumnInfo { Name = "term", TypeName = "TEXT" });
        table.Columns.Add(new ColumnInfo { Name = "doc", TypeName = "INTEGER" });
        table.Columns.Add(new ColumnInfo { Name = "cnt", TypeName = "INTEGER" });
        schema.AddTable(table);
    }

    private static void CreateRTreeTable(DatabaseSchema schema, string tableName, List<string> moduleArguments)
    {
        var columnNames = new List<string>(moduleArguments.Count);
        foreach (string argument in moduleArguments)
            columnNames.Add(argument.Trim().Trim('\'', '"'));

        var table = new TableInfo { Name = tableName, IsRTree = true };
        for (int i = 0; i < columnNames.Count; i++)
        {
            table.Columns.Add(new ColumnInfo
            {
                Name = columnNames[i],
                TypeName = i == 0 ? "INTEGER" : "REAL",
                PrimaryKey = i == 0,
            });
        }

        var index = new RTreeIndex();
        if (columnNames.Count > 0)
            index.IdColumn = columnNames[0];
        index.CoordColumns = columnNames.Count > 1
            ? columnNames.GetRange(1, columnNames.Count - 1)
            : new List<string>();
        table.RTreeIndex = index;
        table.PkColumnIndex = 0;
        schema.AddTable(table);
    }

    private static void ExecuteVirtualTableMarker(in VdbeOp op)
    {
    }

    private void ExecuteRTreeFilter(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor?.RTreeTable == null)
            return;

        int dimensions = op.P2;
        int firstRegister = op.P3;
        var minimums = new double[dimensions];
        var maximums = new double[dimensions];
        for (int dimension = 0; dimension < dimensions; dimension++)
        {
            ref readonly var minimum = ref registers[firstRegister + dimension * 2];
            ref readonly var maximum = ref registers[firstRegister + dimension * 2 + 1];
            minimums[dimension] = (minimum.Flags & MemFlags.Real) != 0
                ? minimum.R
                : IntVal(minimum);
            maximums[dimension] = (maximum.Flags & MemFlags.Real) != 0
                ? maximum.R
                : IntVal(maximum);
        }

        cursor.RTreeScanEnum?.Dispose();
        cursor.RTreeScanEnum = null;
        var matches = cursor.RTreeMatchRowids ??= PooledRowidListPool.Rent();
        matches.Clear();
        foreach (var entry in cursor.RTreeTable.Entries)
        {
            double[] coordinates = entry.Value;
            bool match = true;
            for (int i = 0; i + 1 < coordinates.Length; i += 2)
            {
                int dimension = i / 2;
                if (dimension < maximums.Length && maximums[dimension] < coordinates[i] ||
                    dimension < minimums.Length && minimums[dimension] > coordinates[i + 1])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                matches.Add(entry.Key);
        }
        cursor.RTreeMatchIdx = 0;
    }

    private void ExecuteFtsScan(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        var tableName = op.P4.Z;
        if (cursor?.FtsTable == null || tableName == null ||
            _v.Db is not SatsaviConnection connection)
        {
            return;
        }

        ref readonly var queryMem = ref registers[op.P2];
        if ((queryMem.Flags & MemFlags.Str) == 0 || queryMem.Z == null)
        {
            cursor.FtsMatchRows = new HashSet<long>();
            return;
        }

        var queryUtf8 = queryMem.Z.AsSpan(0, queryMem.N);
        if (!connection.TryGetCachedFtsMatch(tableName, queryUtf8, out var matches))
        {
            string query = System.Text.Encoding.UTF8.GetString(queryUtf8);
            matches = cursor.FtsTable.Match(query);
            connection.CacheFtsMatch(tableName, query, matches);
        }

        cursor.FtsScanEnum?.Dispose();
        cursor.FtsScanEnum = null;
        cursor.FtsMatchRows = matches;
        connection.LastFtsRowid = null;
    }
}
