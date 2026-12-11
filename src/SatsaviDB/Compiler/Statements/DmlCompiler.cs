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

    private static void SetupDmlCtes(List<CteDefinition> ctes, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
        => PhysicalSelectCompiler.SetupDmlCtes(ctes, ctx, b, schema, cteCursorBase);

    private static void EmitReturningFromRegs(List<ResultColumn> returning, int baseReg, int nCols, int rowidReg, TableInfo? table, CompileContext ctx, VdbeBuilder b)
        => PhysicalSelectCompiler.EmitReturningFromRegs(returning, baseReg, nCols, rowidReg, table, ctx, b);

    private static void EmitStrictTypeChecks(TableInfo table, int baseReg, VdbeBuilder b)
        => PhysicalSelectCompiler.EmitStrictTypeChecks(table, baseReg, b);

    private static void EmitCheckConstraints(TableInfo? table, int baseReg, string tableName, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => PhysicalSelectCompiler.EmitCheckConstraints(table, baseReg, tableName, ctx, b, schema);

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
}
