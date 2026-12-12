using System.Runtime.CompilerServices;
using System.Text;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteString(ref VdbeOp op, Mem[] registers)
    {
        string? value = op.P4.Z;
        if (value == null)
        {
            registers[op.P2].SetNull();
            return;
        }

        byte[] bytes = op.P4.Blob ??= Encoding.UTF8.GetBytes(value);
        registers[op.P2].SetStringSpan(bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteNull(in VdbeOp op, Mem[] registers)
    {
        int end = op.P3 >= op.P2 ? op.P3 : op.P2;
        for (int i = op.P2; i <= end; i++)
            registers[i].SetNull();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteBlob(in VdbeOp op, Mem[] registers)
    {
        byte[]? bytes = op.P4.Blob;
        if (bytes == null)
        {
            registers[op.P2].SetBlob(Array.Empty<byte>(), 0);
            return;
        }
        registers[op.P2].SetBlob(bytes, op.P1);
    }

    private static void ExecuteMove(in VdbeOp op, Mem[] registers)
    {
        for (int i = 0; i < op.P3; i++)
        {
            ref Mem source = ref registers[op.P1 + i];
            ref Mem target = ref registers[op.P2 + i];
            if (Unsafe.AreSame(ref source, ref target))
                continue;
            target.Release();
            target = source;
            source = new Mem();
        }
    }

    private static void ExecuteCopy(in VdbeOp op, Mem[] registers)
    {
        for (int i = 0; i <= op.P3; i++)
            CopyOwned(in registers[op.P1 + i], ref registers[op.P2 + i]);
    }

    private static void CopyOwned(in Mem source, ref Mem target)
    {
        if ((source.Flags & (MemFlags.Str | MemFlags.Blob)) == 0 || (source.Flags & MemFlags.Static) != 0 ||
            source.Z == null || Unsafe.AreSame(ref Unsafe.AsRef(in source), ref target))
        {
            Copy(in source, ref target);
            return;
        }

        ReadOnlySpan<byte> bytes = source.Z.AsSpan(0, source.N);
        Span<byte> owned = (source.Flags & MemFlags.Str) != 0
            ? target.PrepareTextWrite(bytes.Length)
            : target.PrepareBlobWrite(bytes.Length);
        bytes.CopyTo(owned);
        target.I = source.I;
        target.R = source.R;
        target.NZero = source.NZero;
        target.Enc = source.Enc;
        target.ESubtype = source.ESubtype;
        target.Flags = (source.Flags & ~(MemFlags.Ephem | MemFlags.Static)) | MemFlags.Dyn;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteNegative(in VdbeOp op, Mem[] registers)
    {
        ref var source = ref registers[op.P1];
        if ((source.Flags & MemFlags.Int) != 0)
            registers[op.P2].SetInt64(-source.I);
        else if ((source.Flags & MemFlags.Real) != 0)
            registers[op.P2].SetDouble(-source.R);
        else
            registers[op.P2].SetNull();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteAbsoluteValue(in VdbeOp op, Mem[] registers)
    {
        ref var source = ref registers[op.P1];
        if ((source.Flags & MemFlags.Int) != 0)
            registers[op.P2].SetInt64(Math.Abs(source.I));
        else if ((source.Flags & MemFlags.Real) != 0)
            registers[op.P2].SetDouble(Math.Abs(source.R));
        else
            Copy(source, ref registers[op.P2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ExecuteAddImmediate(in VdbeOp op, Mem[] registers)
    {
        ref var value = ref registers[op.P1];
        long integer = (value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
            ? value.I
            : (value.Flags & MemFlags.Real) != 0 ? (long)value.R : 0L;
        value.SetInt64(integer + op.P2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ExecuteIfPositive(in VdbeOp op, Mem[] registers)
    {
        ref var value = ref registers[op.P1];
        long integer = (value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
            ? value.I
            : (value.Flags & MemFlags.Real) != 0 ? (long)value.R : 0L;
        if (integer <= 0) return false;
        if (op.P3 != 0) value.SetInt64(integer - op.P3);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ExecuteDecrementAndTestZero(in VdbeOp op, Mem[] registers)
    {
        ref var value = ref registers[op.P1];
        long integer = (value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
            ? value.I
            : 0L;
        if (integer > long.MinValue) integer--;
        value.SetInt64(integer);
        return integer == 0;
    }

}
