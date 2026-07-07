using System;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    internal static SatsaviStatement CompileExplain(
        ExplainStmt ex,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        if (ex.QueryPlan && ex.Inner is Select select)
        {
            var vdbePlan = new VdbeType { ZSql = "EXPLAIN QUERY PLAN" };
            var planBuilder = new VdbeBuilder(vdbePlan);
            EmitRelationalExplainQueryPlan(select, schema, planBuilder, caseSensitiveLike);
            planBuilder.FinalizeProgram();
            return new SatsaviDB.Vdbe.SatsaviStatement(vdbePlan);
        }

        var innerStmt = SqlStatementCompiler.Compile(ex.Inner, schema, pool, caseSensitiveLike);
        var innerVdbe = innerStmt.InternalVdbe;

        var vdbe = new VdbeType { ZSql = ex.QueryPlan ? "EXPLAIN QUERY PLAN" : "EXPLAIN" };
        var b = new VdbeBuilder(vdbe);

        if (ex.QueryPlan)
            EmitExplainQueryPlan(innerVdbe, b);
        else
            EmitExplainOpcodes(innerVdbe, b);

        b.FinalizeProgram();
        return new SatsaviDB.Vdbe.SatsaviStatement(vdbe);
    }

    private static void EmitRelationalExplainQueryPlan(
        Select select,
        DatabaseSchema schema,
        VdbeBuilder b,
        bool caseSensitiveLike)
    {
        b.SetNumCols(4);
        b.SetColName(0, 0, "id");
        b.SetColName(0, 1, "parent");
        b.SetColName(0, 2, "notused");
        b.SetColName(0, 3, "detail");

        int r = b.AllocReg(4);
        var rows = TryExplainWithLogicalPlanner(select, schema, out var logicalRows)
            ? logicalRows
            : SelectPlanBuilder.Explain(select, schema, caseSensitiveLike);
        if (rows.Count == 0)
        {
            b.AddOp2(Opcode.Integer, 1, r + 0);
            b.AddOp2(Opcode.Integer, 0, r + 1);
            b.AddOp2(Opcode.Integer, 0, r + 2);
            b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "PROJECT");
            b.AddOp2(Opcode.ResultRow, r, 4);
        }
        else
        {
            foreach (var row in rows)
            {
                b.AddOp2(Opcode.Integer, row.Id, r + 0);
                b.AddOp2(Opcode.Integer, row.Parent, r + 1);
                b.AddOp2(Opcode.Integer, 0, r + 2);
                b.AddOp4Str(Opcode.String8, 0, r + 3, 0, row.Detail);
                b.AddOp2(Opcode.ResultRow, r, 4);
            }
        }

        b.AddOp0(Opcode.Halt);
    }

    private static bool TryExplainWithLogicalPlanner(
        Select select,
        DatabaseSchema schema,
        out IReadOnlyList<ExplainPlanRow> rows)
    {
        rows = Array.Empty<ExplainPlanRow>();
        if (!CanUseLogicalExplain(select))
            return false;

        try
        {
            var bound = new Binder(schema).BindSelect(select);
            rows = LogicalPhysicalPlanBuilder.Explain(bound, schema);
            return true;
        }
        catch (SatsaviException)
        {
            return false;
        }
    }

    private static bool CanUseLogicalExplain(Select select)
    {
        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null ||
            select.Ctes is { Count: > 0 })
        {
            return false;
        }

        foreach (var item in select.From)
        {
            if (item.TableName == null ||
                item.SubSelect != null ||
                item.ValuesList != null ||
                item.FuncName != null)
            {
                return false;
            }
        }

        return select.From.Count > 0;
    }

    private static void EmitExplainOpcodes(VdbeType inner, VdbeBuilder b)
    {
        b.SetNumCols(8);
        b.SetColName(0, 0, "addr");
        b.SetColName(0, 1, "opcode");
        b.SetColName(0, 2, "p1");
        b.SetColName(0, 3, "p2");
        b.SetColName(0, 4, "p3");
        b.SetColName(0, 5, "p4");
        b.SetColName(0, 6, "p5");
        b.SetColName(0, 7, "comment");

        int r = b.AllocReg(8);

        for (int i = 0; i < inner.NOp; i++)
        {
            var op = inner.AOp[i];
            string opName = op.Opcode.ToString();
            string p4Str = op.P4.Z ?? (op.P4Type == P4Type.Int64 ? op.P4.I64.ToString() : "");

            b.AddOp2(Opcode.Integer, i, r + 0);
            b.AddOp4Str(Opcode.String8, 0, r + 1, 0, opName);
            b.AddOp2(Opcode.Integer, op.P1, r + 2);
            b.AddOp2(Opcode.Integer, op.P2, r + 3);
            b.AddOp2(Opcode.Integer, op.P3, r + 4);
            b.AddOp4Str(Opcode.String8, 0, r + 5, 0, p4Str);
            b.AddOp2(Opcode.Integer, (int)op.P5, r + 6);
            b.AddOp4Str(Opcode.String8, 0, r + 7, 0, "");
            b.AddOp2(Opcode.ResultRow, r, 8);
        }

        b.AddOp0(Opcode.Halt);
    }

    private static void EmitExplainQueryPlan(VdbeType inner, VdbeBuilder b)
    {
        b.SetNumCols(4);
        b.SetColName(0, 0, "id");
        b.SetColName(0, 1, "parent");
        b.SetColName(0, 2, "notused");
        b.SetColName(0, 3, "detail");

        int r = b.AllocReg(4);
        int id = 0;

        for (int i = 0; i < inner.NOp; i++)
        {
            var op = inner.AOp[i];
            string? detail = null;

            switch (op.Opcode)
            {
                case Opcode.OpenRead:
                    detail = $"SCAN table (cursor {op.P1}, root page {op.P2})";
                    break;
                case Opcode.OpenWrite:
                    detail = $"SCAN table for update (cursor {op.P1}, root page {op.P2})";
                    break;
                case Opcode.OpenIndex:
                    detail = $"SEARCH using index {op.P4.Z ?? "?"} (cursor {op.P1})";
                    break;
                case Opcode.SeekGE:
                case Opcode.SeekGT:
                case Opcode.SeekLE:
                case Opcode.SeekLT:
                    detail = $"SEEK on cursor {op.P1} ({op.Opcode})";
                    break;
                case Opcode.Sort:
                case Opcode.SorterSort:
                    detail = "USE TEMP B-TREE FOR ORDER BY";
                    break;
            }

            if (detail != null)
            {
                id++;
                b.AddOp2(Opcode.Integer, id, r + 0);
                b.AddOp2(Opcode.Integer, 0, r + 1);
                b.AddOp2(Opcode.Integer, 0, r + 2);
                b.AddOp4Str(Opcode.String8, 0, r + 3, 0, detail);
                b.AddOp2(Opcode.ResultRow, r, 4);
            }
        }

        if (id == 0)
        {
            b.AddOp2(Opcode.Integer, 1, r + 0);
            b.AddOp2(Opcode.Integer, 0, r + 1);
            b.AddOp2(Opcode.Integer, 0, r + 2);
            b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "MATERIALIZE");
            b.AddOp2(Opcode.ResultRow, r, 4);
        }

        b.AddOp0(Opcode.Halt);
    }
}
