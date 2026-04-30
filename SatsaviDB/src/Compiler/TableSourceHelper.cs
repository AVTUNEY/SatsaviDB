using System;
using System.Collections.Generic;
using SatsaviDB.Compiler;

namespace SatsaviDB.Compiler
{
    /// <summary>
    /// Helper class for creating and managing table information objects.
    /// Extracted from SelectCompiler to improve code organization.
    /// </summary>
    internal static class TableSourceHelper
    {
        /// <summary>
        /// Create a stub table info with just a name and schema.
        /// Used when actual table metadata is not available.
        /// </summary>
        internal static TableInfo CreateStubTable(string name)
            => new TableInfo { Name = name, Schema = "main" };

        /// <summary>
        /// Create table info from a subquery SELECT statement.
        /// Infers column names and types from the subquery's result columns.
        /// </summary>
        internal static TableInfo CreateSubQueryTable(string alias, Select subSelect, List<string>? columnNames = null)
        {
            var tableInfo = new TableInfo { Name = alias, Schema = "main" };

            // Navigate to the first SELECT in a UNION chain
            var branch = subSelect;
            while (branch.Prior != null) 
                branch = branch.Prior;

            // Extract column information from the first SELECT
            int columnIndex = 0;
            foreach (var resultColumn in branch.Columns)
            {
                string columnName = ResolveColumnName(columnNames, columnIndex, resultColumn);
                tableInfo.Columns.Add(new ColumnInfo { Name = columnName, Index = columnIndex++ });
            }

            return tableInfo;
        }

        /// <summary>
        /// Create table info for table-valued functions (TVF).
        /// Handles special functions like pragma_table_info, generate_series, etc.
        /// </summary>
        internal static TableInfo CreateTableValuedFunctionTable(string functionName, string alias)
        {
            string normalizedName = functionName.ToLowerInvariant();

            return normalizedName switch
            {
                "pragma_table_info" or "pragma_table_xinfo" => CreatePragmaTableInfo(alias),
                "generate_series" => CreateGenerateSeriesTable(alias),
                "pragma_index_list" => CreatePragmaIndexListTable(alias),
                _ => CreateJsonEachTable(alias)
            };
        }

        /// <summary>
        /// Create table info for pragma_table_info TVF.
        /// </summary>
        private static TableInfo CreatePragmaTableInfo(string alias)
        {
            var tableInfo = new TableInfo { Name = alias, Schema = "main" };
            string[] columnNames = { "cid", "name", "type", "notnull", "dflt_value", "pk" };
            
            for (int i = 0; i < columnNames.Length; i++)
                tableInfo.Columns.Add(new ColumnInfo { Name = columnNames[i], Index = i });

            return tableInfo;
        }

        /// <summary>
        /// Create table info for generate_series TVF.
        /// </summary>
        private static TableInfo CreateGenerateSeriesTable(string alias)
        {
            var tableInfo = new TableInfo { Name = alias, Schema = "main" };
            tableInfo.Columns.Add(new ColumnInfo { Name = "value", Index = 0 });
            return tableInfo;
        }

        /// <summary>
        /// Create table info for pragma_index_list TVF.
        /// </summary>
        private static TableInfo CreatePragmaIndexListTable(string alias)
        {
            var tableInfo = new TableInfo { Name = alias, Schema = "main" };
            string[] columnNames = { "seq", "name", "unique", "origin", "partial" };
            
            for (int i = 0; i < columnNames.Length; i++)
                tableInfo.Columns.Add(new ColumnInfo { Name = columnNames[i], Index = i });

            return tableInfo;
        }

        /// <summary>
        /// Create table info for json_each TVF.
        /// </summary>
        internal static TableInfo CreateJsonEachTable(string alias)
        {
            var tableInfo = new TableInfo { Name = alias, Schema = "main" };
            string[] columnNames = { "key", "value", "type", "atom", "id", "parent", "fullkey", "path" };
            
            for (int i = 0; i < columnNames.Length; i++)
                tableInfo.Columns.Add(new ColumnInfo { Name = columnNames[i], Index = i });

            return tableInfo;
        }

        /// <summary>
        /// Resolve the actual column name from result column info.
        /// Uses provided column names if available, otherwise infers from expression.
        /// </summary>
        private static string ResolveColumnName(List<string>? providedColumnNames, int index, ResultColumn resultColumn)
        {
            // If column names were explicitly provided, use them
            if (providedColumnNames != null && index < providedColumnNames.Count)
                return providedColumnNames[index];

            // Use alias if provided
            if (!string.IsNullOrEmpty(resultColumn.Alias))
                return resultColumn.Alias;

            // If expression is a simple column reference, use its name
            if (resultColumn.Expression?.Kind == ExprKind.Column)
                return resultColumn.Expression.Name ?? $"col{index}";

            // Default to generic column name
            return $"col{index}";
        }
    }
}
