using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class DistinctKeyEmission
{
    public static void EmitKeyRecord(VdbeBuilder b, int baseReg, int count, int keyReg, int[]? collations)
    {
        int addr = collations == null
            ? b.AddOp3(Opcode.MakeRecord, baseReg, count, keyReg)
            : b.AddOp4(Opcode.MakeRecord, baseReg, count, keyReg, new P4Union { Ai = collations }, P4Type.IntArray);
        b.Vdbe.AOp[addr].P5 = VdbeOpFlags.DistinctKeyRecord;
    }

    public static int[]? Collations(IReadOnlyList<ResultColumn> columns, int count, CompileContext? ctx)
    {
        if (ctx == null)
            return null;
        int[]? codes = null;
        for (int i = 0; i < count && i < columns.Count; i++)
        {
            var expr = columns[i].Expression;
            int code = expr == null ? VdbeOpFlags.DistinctKeyBinary : CollationCode(ExprCompiler.GetOrderByCollation(expr, ctx));
            if (code == VdbeOpFlags.DistinctKeyBinary)
                continue;
            codes ??= new int[count];
            codes[i] = code;
        }
        return codes;
    }

    public static int CollationCode(string? collation)
    {
        if (string.Equals(collation, "NOCASE", StringComparison.OrdinalIgnoreCase))
            return VdbeOpFlags.DistinctKeyNoCase;
        if (string.Equals(collation, "RTRIM", StringComparison.OrdinalIgnoreCase))
            return VdbeOpFlags.DistinctKeyRtrim;
        return VdbeOpFlags.DistinctKeyBinary;
    }
}
