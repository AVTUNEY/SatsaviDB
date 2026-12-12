using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    internal static void Compile(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
        => CompileInsert(ins, b, schema);

    internal static void Compile(UpdateStmt upd, VdbeBuilder b, DatabaseSchema schema)
        => CompileUpdate(upd, b, schema);

    internal static void Compile(DeleteStmt del, VdbeBuilder b, DatabaseSchema schema)
        => CompileDelete(del, b, schema);

    internal static bool IsCatalogTable(TableInfo table)
        => SqlIdentifier.Equals(table.Name, SchemaTableNames.Master) ||
           SqlIdentifier.Equals(table.Name, SchemaTableNames.TempMaster);

    internal static string CatalogTableName(TableInfo table)
        => DdlCompiler.IsTempSchema(table.Schema) ? SchemaTableNames.TempMaster : SchemaTableNames.Master;

    private static void EnsureTableMayBeModified(TableInfo table, DatabaseSchema schema)
    {
        if (IsCatalogTable(table) && !schema.WritableSchema)
            throw new SatsaviException($"table {CatalogTableName(table)} may not be modified");
    }

    private static void SetupDmlCtes(List<CteDefinition> ctes, List<FromItem> readers, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
        => PhysicalSelectCompiler.SetupDmlCtes(ctes, readers, ctx, b, schema, cteCursorBase);

    private static List<ResultColumn>? ExpandReturning(List<ResultColumn>? returning, TableInfo table)
    {
        if (returning == null || returning.Count == 0)
            return returning;
        var expanded = new List<ResultColumn>(returning.Count + table.Columns.Count);
        foreach (var column in returning)
        {
            bool tableStar = column.TableStar != null ||
                             (column.Expression is { Kind: ExprKind.Star } star && star.TableName != null);
            if (tableStar)
                throw new SatsaviException("RETURNING may not use \"TABLE.*\" wildcards");
            if (!column.IsStar && column.Expression?.Kind != ExprKind.Star)
            {
                expanded.Add(column);
                continue;
            }

            foreach (var tableColumn in table.Columns)
            {
                expanded.Add(new ResultColumn
                {
                    Expression = new Expr { Kind = ExprKind.Column, Name = tableColumn.Name },
                    Alias = tableColumn.Name,
                });
            }
        }

        return expanded;
    }

    private static void SetReturningColumnNames(VdbeBuilder b, List<ResultColumn>? returning, TableInfo? table)
    {
        int count = returning?.Count ?? 0;
        b.SetNumCols(count);
        for (int i = 0; i < count; i++)
            b.SetColName(i, 0, ReturningColumnName(returning![i], table));
    }

    private static string ReturningColumnName(ResultColumn column, TableInfo? table)
    {
        if (column.Alias != null)
            return column.Alias;
        var expr = column.Expression;
        if (expr == null)
            return "";
        bool rowidReference = expr.Kind == ExprKind.Rowid ||
                              (expr.Kind == ExprKind.Column && expr.Name != null && IsRowidName(expr.Name) &&
                               table?.ColumnIndex(expr.Name) < 0);
        if (rowidReference && table != null)
        {
            int alias = RowidAliasColumn(table);
            return alias >= 0 ? table.Columns[alias].Name : expr.Name ?? "rowid";
        }

        if (expr.Kind == ExprKind.Column && table != null && table.ColumnIndex(expr.Name ?? "") is int index && index >= 0)
            return table.Columns[index].Name;
        return column.SourceName ?? StatementSerializer.ExprToSql(expr);
    }

    private static void EmitReturningFromRegs(List<ResultColumn> returning, int baseReg, int nCols, int rowidReg, TableInfo? table, CompileContext ctx, VdbeBuilder b)
        => PhysicalSelectCompiler.EmitReturningFromRegs(returning, baseReg, nCols, rowidReg, table, ctx, b);

    private static List<WhereTerm> CollectWhereTerms(Expr? where)
        => PhysicalSelectCompiler.CollectWhereTerms(where);

    private static QueryPlan SelectQueryPlan(List<WhereTerm> terms, string tableName, TableInfo table, DatabaseSchema schema)
        => PhysicalSelectCompiler.SelectQueryPlan(terms, tableName, table, schema);

    private static void MarkUntrackedResidualIfNeeded(Expr? where, QueryPlan plan)
        => PhysicalSelectCompiler.MarkUntrackedResidualIfNeeded(where, plan);

    private static bool IsReferencedByForeignKey(string tableName, DatabaseSchema schema)
    {
        foreach (var child in schema.AllTables())
        {
            foreach (var foreignKey in child.ForeignKeys)
            {
                if (SqlIdentifier.Equals(foreignKey.ParentTable, tableName))
                    return true;
            }
        }

        return false;
    }

    private readonly record struct DmlLimit(bool Active, int LimitReg, int CountReg, int OffsetReg, bool HasOffset);

    private static DmlLimit EmitLimitSetup(Expr? limit, Expr? offset, CompileContext ctx, VdbeBuilder b)
    {
        if (limit == null)
            return default;
        int limitReg = ctx.AllocTemp();
        ExprCompiler.CompileRowCount(limit, limitReg, ctx);
        int zeroReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, zeroReg);
        int nonNegative = b.MakeLabel();
        b.AddOp3(Opcode.Ge, limitReg, nonNegative, zeroReg);
        b.AddOp2(Opcode.Null, 0, limitReg);
        b.ResolveLabel(nonNegative);
        int countReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, countReg);
        int offsetReg = 0;
        if (offset != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.CompileRowCount(offset, offsetReg, ctx);
        }
        return new DmlLimit(true, limitReg, countReg, offsetReg, offset != null);
    }

    private static void EmitLimitCheck(DmlLimit limit, int skipRowLabel, int exitLabel, VdbeBuilder b)
    {
        if (!limit.Active)
            return;
        if (limit.HasOffset)
            b.AddOp3(Opcode.IfPos, limit.OffsetReg, skipRowLabel, 1);
        b.AddOp3(Opcode.Ge, limit.CountReg, exitLabel, limit.LimitReg);
        b.AddOp2(Opcode.AddImm, limit.CountReg, 1);
    }
}
