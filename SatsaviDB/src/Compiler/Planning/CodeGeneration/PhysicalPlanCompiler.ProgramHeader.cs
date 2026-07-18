using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static void EmitProgramHeader(VdbeBuilder b)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
    }
}
