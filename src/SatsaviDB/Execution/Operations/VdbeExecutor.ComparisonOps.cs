using System.Runtime.CompilerServices;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    internal const int ComparisonAffinityMask = 0x47;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldJumpComparison(in VdbeOp op, Mem[] registers)
    {
        bool anyNull = (registers[op.P1].Flags & MemFlags.Null) != 0 ||
            (registers[op.P3].Flags & MemFlags.Null) != 0;
        if (anyNull) return (op.P5 & 0x10) != 0;

        int affinity = op.P5 & ComparisonAffinityMask;
        int comparison = affinity >= (int)Affinity.Text &&
                         ((registers[op.P1].Flags | registers[op.P3].Flags) & MemFlags.Str) != 0
            ? VdbeMem.CompareWithAffinity(registers[op.P1], registers[op.P3], (Affinity)affinity, ComparisonCollation(in op))
            : VdbeMem.Compare(registers[op.P1], registers[op.P3], ComparisonCollation(in op));
        return op.Opcode switch
        {
            Opcode.Eq => comparison == 0,
            Opcode.Ne => comparison != 0,
            Opcode.Lt => comparison < 0,
            Opcode.Le => comparison <= 0,
            Opcode.Gt => comparison > 0,
            Opcode.Ge => comparison >= 0,
            _ => false,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldJumpNotEqualNull(in VdbeOp op, Mem[] registers)
    {
        bool leftNull = (registers[op.P1].Flags & MemFlags.Null) != 0;
        bool rightNull = (registers[op.P3].Flags & MemFlags.Null) != 0;
        if (leftNull || rightNull) return leftNull != rightNull;
        return VdbeMem.Compare(registers[op.P1], registers[op.P3], ComparisonCollation(in op)) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string? ComparisonCollation(in VdbeOp op)
        => op.P4Type == P4Type.Static ? op.P4.Z : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldJumpIntegerComparison(in VdbeOp op, Mem[] registers)
    {
        ref readonly var value = ref registers[op.P1];
        bool isNull = (value.Flags & MemFlags.Null) != 0;
        if (isNull) return (op.P5 & 0x10) != 0;

        int comparison = (value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
            ? value.I.CompareTo((long)op.P3)
            : (value.Flags & MemFlags.Real) != 0
                ? value.R.CompareTo((double)op.P3)
                : 1;
        return op.Opcode switch
        {
            Opcode.EqInt => comparison == 0,
            Opcode.NeInt => comparison != 0,
            Opcode.LtInt => comparison < 0,
            Opcode.LeInt => comparison <= 0,
            Opcode.GtInt => comparison > 0,
            Opcode.GeInt => comparison >= 0,
            _ => false,
        };
    }
}
