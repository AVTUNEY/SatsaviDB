using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    internal static void EmitMemLiteral(Mem m, int targetReg, VdbeBuilder b)
    {
        if ((m.Flags & MemFlags.Null) != 0)
        {
            b.AddOp2(Opcode.Null, 0, targetReg);
        }
        else if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (m.I >= int.MinValue && m.I <= int.MaxValue)
                b.AddOp2(Opcode.Integer, (int)m.I, targetReg);
            else
                b.AddOp4(Opcode.Int64, 0, targetReg, 0, new P4Union { I64 = m.I }, P4Type.Int64);
        }
        else if ((m.Flags & MemFlags.Real) != 0)
        {
            b.AddOp4(Opcode.Real, 0, targetReg, 0, new P4Union { R = m.R }, P4Type.Real);
        }
        else if ((m.Flags & MemFlags.Str) != 0)
        {
            string s = m.Z != null ? System.Text.Encoding.UTF8.GetString(m.Z, 0, m.N) : string.Empty;
            b.AddOp4Str(Opcode.String8, 0, targetReg, 0, s);
        }
        else if ((m.Flags & MemFlags.Blob) != 0)
        {
            byte[] bytes = m.Z != null ? m.Z[..m.N] : Array.Empty<byte>();
            b.AddOp4(Opcode.Blob, bytes.Length, targetReg, 0, new P4Union { Blob = bytes }, P4Type.Blob);
        }
        else
        {
            b.AddOp2(Opcode.Null, 0, targetReg);
        }
    }
}
