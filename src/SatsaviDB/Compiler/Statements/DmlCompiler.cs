using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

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
        => string.Equals(table.Name, SchemaTableNames.Master, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(table.Name, SchemaTableNames.TempMaster, StringComparison.OrdinalIgnoreCase);

    internal static string CatalogTableName(TableInfo table)
        => DdlCompiler.IsTempSchema(table.Schema) ? SchemaTableNames.TempMaster : SchemaTableNames.Master;

    private static void EnsureTableMayBeModified(TableInfo table, DatabaseSchema schema)
    {
        if (IsCatalogTable(table) && !schema.WritableSchema)
            throw new SatsaviException($"table {CatalogTableName(table)} may not be modified");
    }

    private static void SetupDmlCtes(List<CteDefinition> ctes, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
        => PhysicalSelectCompiler.SetupDmlCtes(ctes, ctx, b, schema, cteCursorBase);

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
                if (string.Equals(foreignKey.ParentTable, tableName, StringComparison.OrdinalIgnoreCase))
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
        ExprCompiler.Compile(limit, limitReg, ctx);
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
            ExprCompiler.Compile(offset, offsetReg, ctx);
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
