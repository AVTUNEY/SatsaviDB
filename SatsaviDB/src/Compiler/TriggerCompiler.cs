using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

internal static class TriggerCompiler
{
    internal static void Compile(CreateTriggerStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        if (!ct.IfNotExists || !schema.TriggerExists(ct.Name, ct.Schema ?? "main"))
        {
            var trig = new TriggerInfo
            {
                Name = ct.Name,
                Schema = ct.Schema ?? "main",
                Timing = ct.Timing,
                Event = ct.Event,
                Table = ct.Table,
                When = ct.When,
                Body = ct.Body,
                UpdateCols = ct.UpdateCols,
            };
            schema.AddTrigger(trig);
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(DropTriggerStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        if (!dt.IfExists || schema.TriggerExists(dt.Name, dt.Schema ?? "main"))
            schema.DropTrigger(dt.Name, dt.Schema ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void EmitTriggers(string table, TriggerEvent evt, TriggerTiming timing,
        DatabaseSchema schema, VdbeBuilder b,
        int newRowBase = 0, int nCols = 0, int oldRowBase = 0,
        IEnumerable<string>? updatedCols = null)
    {
        foreach (var trig in schema.TriggersForTable(table, evt, timing, updatedCols))
        {
            string whenSql = trig.When != null ? StatementSerializer.ExprToSql(trig.When) : "";
            foreach (var bodyStmt in trig.Body)
            {
                string sql;
                try { sql = StatementSerializer.ToSql(bodyStmt); }
                catch { continue; }

                string encoded = table + "\x01" + whenSql + "\x02" + sql;
                b.AddOp4Str(Opcode.VCallStmt, newRowBase, nCols, oldRowBase, encoded);
            }
        }
    }
}

