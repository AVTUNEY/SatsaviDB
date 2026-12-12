using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DdlCompiler
{
    private static void CompileCreateTableAsSelect(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        var select = ct.AsSelect!;
        string selectSql = (ct.OriginalSql != null ? SchemaSqlRewriter.SelectTextOfCreate(ct.OriginalSql) : null)
            ?? StatementSerializer.SelectToSql(select);
        var columns = DescribeResultColumns(select, schema);
        string sqlText = BuildCreateTableSql(ct.Table, columns);
        var definition = (CreateTableStmt)new Parser(sqlText).ParseOne();
        var table = SchemaObjectFactory.CreateTable(definition, schema, sqlText);
        table.Name = ct.Table;

        bool isNonMainSchema = !string.IsNullOrEmpty(ct.Schema) &&
                               !string.Equals(ct.Schema, "main", StringComparison.OrdinalIgnoreCase);
        string tableTag = isNonMainSchema ? $"{ct.Schema}.{ct.Table}" : ct.Table;
        string masterTag = isNonMainSchema ? $"{ct.Schema}.{CatalogWriter.MasterTable}" : CatalogWriter.MasterTable;

        int rootReg = b.AllocReg(1);
        b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, tableTag);
        CatalogWriter.InsertRow(b, 0, "table", ct.Table, ct.Table, rootReg, sqlText, masterTag);

        const int rowsCursor = 1;
        const int targetCursor = 2;
        int columnCount = columns.Count;
        b.AllocCursor(targetCursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, rowsCursor, columnCount);
        b.AddOp4Str(Opcode.SubQueryEval, rowsCursor, 0, 0, selectSql);
        b.AddOp4Str(Opcode.OpenWrite, targetCursor, 0, 0, tableTag);
        int valuesReg = b.AllocReg(columnCount);
        int rowidReg = b.AllocReg(1);
        int recordReg = b.AllocReg(1);
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, rowsCursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        for (int i = 0; i < columnCount; i++)
            b.AddOp3(Opcode.Column, rowsCursor, i, valuesReg + i);
        b.AddOp3(Opcode.NewRowid, targetCursor, rowidReg, 0);
        ExprCompiler.EmitStorageAffinity(b, table, valuesReg, columnCount);
        b.AddOp3(Opcode.MakeRecord, valuesReg, columnCount, recordReg);
        b.AddOp3(Opcode.Insert, targetCursor, recordReg, rowidReg);
        b.AddOp2(Opcode.Next, rowsCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp1(Opcode.Close, targetCursor);
        b.AddOp1(Opcode.Close, rowsCursor);
        CatalogWriter.EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);

        if (isNonMainSchema)
            schema.AddTableWithSchema(table, ct.Schema!);
        else
            schema.AddTable(table);
    }

    private static List<(string Name, string Type)> DescribeResultColumns(Select select, DatabaseSchema schema)
    {
        var names = new List<string>();
        using (var probe = SqlStatementCompiler.Compile(select, schema))
        {
            for (int i = 0; i < probe.InternalVdbe.NResColumn; i++)
                names.Add(probe.ColumnName(i) ?? $"column{i + 1}");
        }

        var types = ResultColumnTypes(select, schema);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = new List<(string, string)>(names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            string name = names[i];
            for (int suffix = 1; !used.Add(name); suffix++)
                name = $"{names[i]}:{suffix}";
            columns.Add((name, types.Count == names.Count ? types[i] : string.Empty));
        }

        return columns;
    }

    private static List<string> ResultColumnTypes(Select select, DatabaseSchema schema)
    {
        while (select.Prior != null)
            select = select.Prior;

        var ctx = new CompileContext { Builder = new VdbeBuilder(new VdbeType()), Schema = schema };
        int cursor = 0;
        foreach (var from in select.From)
        {
            TableInfo? source = null;
            if (from.TableName != null)
            {
                source = schema.FindTable(from.TableName, from.SchemaName ?? "main");
            }
            else if (from.SubSelect != null)
            {
                source = MetadataCompiler.MakeSubSelectTableInfo(from.Alias ?? string.Empty, from.SubSelect);
                var nestedTypes = ResultColumnTypes(from.SubSelect, schema);
                if (nestedTypes.Count == source.Columns.Count)
                {
                    for (int i = 0; i < nestedTypes.Count; i++)
                        source.Columns[i].TypeName = nestedTypes[i];
                }
            }

            if (source != null)
                ctx.Tables.Add((from.Alias ?? from.TableName ?? string.Empty, source, cursor++));
        }

        var types = new List<string>();
        foreach (var column in PhysicalSelectCompiler.ExpandResultColumns(select.Columns, ctx))
            types.Add(ExpressionTypeName(column.Expression, ctx));
        return types;
    }

    private static string ExpressionTypeName(Expr? expression, CompileContext ctx)
    {
        if (expression == null)
            return string.Empty;
        if (expression.Kind == ExprKind.Cast)
            return AffinityTypeName(expression.CastType);
        if (expression.Kind != ExprKind.Column || expression.Name == null)
            return string.Empty;

        foreach (var (alias, table, _) in ctx.Tables)
        {
            if (expression.TableName != null &&
                !string.Equals(expression.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            var column = table.FindColumn(expression.Name);
            if (column != null)
                return AffinityTypeName(column.TypeName);
        }

        return string.Empty;
    }

    private static string AffinityTypeName(string? declaredType)
    {
        if (string.IsNullOrWhiteSpace(declaredType))
            return string.Empty;
        string type = declaredType.ToUpperInvariant();
        if (type.Contains("INT", StringComparison.Ordinal))
            return "INT";
        if (type.Contains("CHAR", StringComparison.Ordinal) || type.Contains("CLOB", StringComparison.Ordinal) ||
            type.Contains("TEXT", StringComparison.Ordinal))
            return "TEXT";
        if (type.Contains("BLOB", StringComparison.Ordinal))
            return string.Empty;
        if (type.Contains("REAL", StringComparison.Ordinal) || type.Contains("FLOA", StringComparison.Ordinal) ||
            type.Contains("DOUB", StringComparison.Ordinal))
            return "REAL";
        return "NUM";
    }

    private static string BuildCreateTableSql(string tableName, List<(string Name, string Type)> columns)
    {
        var sql = new StringBuilder("CREATE TABLE ");
        sql.Append(SchemaSqlRewriter.IdentifierText(tableName)).Append('(');
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
                sql.Append(',');
            sql.Append(SchemaSqlRewriter.IdentifierText(columns[i].Name));
            if (columns[i].Type.Length > 0)
                sql.Append(' ').Append(columns[i].Type);
        }

        return sql.Append(')').ToString();
    }
}
