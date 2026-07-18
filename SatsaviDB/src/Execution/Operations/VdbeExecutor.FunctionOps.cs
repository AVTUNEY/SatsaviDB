using System.Buffers;
using System.Text;
using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static bool TryFastUnaryStringFunction(string? name, in Mem arg, ref Mem result)
    {
        if (name == null)
            return false;

        if (string.Equals(name, "length", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "char_length", StringComparison.OrdinalIgnoreCase))
        {
            FastLength(in arg, ref result);
            return true;
        }

        if (string.Equals(name, "lower", StringComparison.OrdinalIgnoreCase))
        {
            FastLower(in arg, ref result);
            return true;
        }

        return false;
    }

    private static void FastLength(in Mem arg, ref Mem result)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return;
        }

        if ((arg.Flags & MemFlags.Blob) != 0)
        {
            result.SetInt64(arg.N);
            return;
        }

        if ((arg.Flags & MemFlags.Str) != 0 && arg.Z != null)
        {
            result.SetInt64(CountUtf8CodePoints(arg.Z.AsSpan(0, arg.N)));
            return;
        }

        result.SetInt64(CountUtf16CodePoints(MemToInvariantString(in arg)));
    }

    private static void FastLower(in Mem arg, ref Mem result)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return;
        }

        if ((arg.Flags & MemFlags.Str) != 0 && arg.Z != null)
        {
            ReadOnlySpan<byte> source = arg.Z.AsSpan(0, arg.N);
            bool changed = false;
            for (int i = 0; i < source.Length; i++)
            {
                byte b = source[i];
                if (b >= 0x80)
                {
                    result.SetStringSpan(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(source).ToLowerInvariant()));
                    return;
                }
                changed |= b >= (byte)'A' && b <= (byte)'Z';
            }

            if (!changed)
            {
                result.SetStringSpan(source);
                return;
            }

            byte[]? rented = null;
            Span<byte> dest = source.Length <= 256
                ? stackalloc byte[source.Length]
                : (rented = ArrayPool<byte>.Shared.Rent(source.Length)).AsSpan(0, source.Length);
            try
            {
                for (int i = 0; i < source.Length; i++)
                {
                    byte b = source[i];
                    dest[i] = b >= (byte)'A' && b <= (byte)'Z' ? (byte)(b + 32) : b;
                }
                result.SetStringSpan(dest);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        result.SetStringSpan(Encoding.UTF8.GetBytes(MemToInvariantString(in arg).ToLowerInvariant()));
    }

    private static int CountUtf8CodePoints(ReadOnlySpan<byte> utf8)
    {
        int count = 0, i = 0;
        while (i < utf8.Length)
        {
            byte b = utf8[i];
            if (b < 0x80) i++;
            else if ((b & 0xE0) == 0xC0) i += 2;
            else if ((b & 0xF0) == 0xE0) i += 3;
            else i += 4;
            count++;
        }
        return count;
    }

    private static int CountUtf16CodePoints(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length;)
        {
            i += char.IsSurrogatePair(text, i) ? 2 : 1;
            count++;
        }
        return count;
    }

    private static string MemToInvariantString(in Mem m)
    {
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return m.R.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return string.Empty;
    }

    private void ExecuteScalarFunction(ref VdbeOp op, Mem[] registers)
    {
        int argumentCount = op.P1;
        int argumentBase = op.P2;
        int resultRegister = op.P3;

        var function = op.P4.FuncCache;
        if (function == null)
        {
            function = FunctionRegistry.Lookup(op.P4.Z);
            op.P4.FuncCache = function;
        }

        if (function?.Scalar == null)
        {
            registers[resultRegister].SetNull();
            return;
        }

        if (argumentCount == 1 &&
            TryFastUnaryStringFunction(op.P4.Z, in registers[argumentBase], ref registers[resultRegister]))
        {
            return;
        }

        var arguments = RentArgsBuf(argumentCount);
        for (int i = 0; i < argumentCount; i++)
            arguments[i] = registers[argumentBase + i];

        _frame.FunctionContext.Reset(registers, resultRegister, argumentCount, _v.Db);
        function.Scalar(_frame.FunctionContext, arguments);
    }

    private void ExecuteAggregateStep(ref VdbeOp op, Mem[] registers)
    {
        int argumentCount = op.P1;
        int argumentBase = op.P2;
        int accumulatorRegister = op.P3;

        var function = op.P4.FuncCache;
        if (function == null)
        {
            function = FunctionRegistry.Lookup(op.P4.Z);
            op.P4.FuncCache = function;
        }

        if (!TryGetAgg(accumulatorRegister, out var aggregate))
        {
            aggregate = AggregateContextPool.Rent();
            SetAgg(accumulatorRegister, aggregate);
        }
        var context = aggregate!;

        if (TryStepAggFast(function?.AggFastKind ?? SatsaviAggFastKind.None,
                argumentCount, registers, argumentBase, context))
        {
            return;
        }

        if (function?.Step == null)
            return;

        var arguments = RentArgsBuf(argumentCount);
        for (int i = 0; i < argumentCount; i++)
            arguments[i] = registers[argumentBase + i];

        context.ArgCount = argumentCount;
        function.Step(context, arguments);
    }

    private void ExecuteAggregateFinal(ref VdbeOp op, Mem[] registers)
    {
        int accumulatorRegister = op.P1;
        int resultRegister = op.P2 != 0 ? op.P2 : op.P1;

        var function = op.P4.FuncCache;
        if (function == null)
        {
            function = FunctionRegistry.Lookup(op.P4.Z);
            op.P4.FuncCache = function;
        }

        if (function?.Final == null)
        {
            registers[resultRegister].SetNull();
            return;
        }

        bool rentedForFinalOnly = false;
        if (!TryGetAgg(accumulatorRegister, out var aggregate))
        {
            aggregate = AggregateContextPool.Rent();
            rentedForFinalOnly = true;
        }
        var context = aggregate!;

        if (TryFinalAggFast(function.AggFastKind, context, ref registers[resultRegister]))
        {
            if (rentedForFinalOnly)
                AggregateContextPool.Return(context);
            else
                RemoveAgg(accumulatorRegister);
            return;
        }

        _frame.FunctionContext.Reset(registers, resultRegister, 0);
        function.Final(context, _frame.FunctionContext);

        if (rentedForFinalOnly)
            AggregateContextPool.Return(context);
        else
            RemoveAgg(accumulatorRegister);
    }
}
