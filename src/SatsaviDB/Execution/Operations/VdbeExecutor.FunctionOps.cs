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
            FastAsciiCase(in arg, ref result, toUpper: false);
            return true;
        }

        if (string.Equals(name, "upper", StringComparison.OrdinalIgnoreCase))
        {
            FastAsciiCase(in arg, ref result, toUpper: true);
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

    private static void FastAsciiCase(in Mem arg, ref Mem result, bool toUpper)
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
                changed |= toUpper
                    ? b >= (byte)'a' && b <= (byte)'z'
                    : b >= (byte)'A' && b <= (byte)'Z';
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
                    if (toUpper && b >= (byte)'a' && b <= (byte)'z')
                        b = (byte)(b - 32);
                    else if (!toUpper && b >= (byte)'A' && b <= (byte)'Z')
                        b = (byte)(b + 32);
                    dest[i] = b;
                }
                result.SetStringSpan(dest);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
            return;
        }

        string text = MemToInvariantString(in arg);
        result.SetStringSpan(Encoding.UTF8.GetBytes(toUpper ? text.ToUpperInvariant() : text.ToLowerInvariant()));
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
            return VdbeMem.FormatDouble(m.R);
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
            function = FunctionRegistry.LookupScalar(op.P4.Z, argumentCount);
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

        if (TryFastUtf8StringFunction(op.P4.Z, argumentCount, registers,
                argumentBase, ref registers[resultRegister]))
        {
            return;
        }

        var arguments = RentArgsBuf(argumentCount);
        for (int i = 0; i < argumentCount; i++)
            arguments[i] = registers[argumentBase + i];

        _frame.FunctionContext.Reset(registers, resultRegister, argumentCount, _v.Db);
        function.Scalar(_frame.FunctionContext, arguments);
    }

    private static bool TryFastUtf8StringFunction(string? name, int argumentCount,
        Mem[] registers, int argumentBase, ref Mem result)
    {
        if (name == null)
            return false;

        if ((argumentCount == 2 || argumentCount == 3) &&
            (string.Equals(name, "substr", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(name, "substring", StringComparison.OrdinalIgnoreCase)))
        {
            return TryFastAsciiSubstring(
                registers, argumentBase, argumentCount, ref result);
        }

        if (argumentCount == 3 &&
            string.Equals(name, "replace", StringComparison.OrdinalIgnoreCase))
        {
            return TryFastUtf8Replace(registers, argumentBase, ref result);
        }

        return false;
    }

    private static bool TryFastAsciiSubstring(Mem[] registers, int argumentBase,
        int argumentCount, ref Mem result)
    {
        ref Mem value = ref registers[argumentBase];
        if ((value.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return true;
        }
        if ((value.Flags & MemFlags.Str) == 0 || value.Z == null)
            return false;

        ReadOnlySpan<byte> source = value.Z.AsSpan(0, value.N);
        for (int i = 0; i < source.Length; i++)
            if (source[i] >= 0x80 || source[i] == 0) return false;

        ref Mem startValue = ref registers[argumentBase + 1];
        if ((startValue.Flags & MemFlags.Int) == 0)
            return false;
        long p1 = startValue.I;
        long p2 = SatsaviLimits.MaxLength;
        if (argumentCount == 3)
        {
            ref Mem lengthValue = ref registers[argumentBase + 2];
            if ((lengthValue.Flags & MemFlags.Int) == 0)
                return false;
            p2 = lengthValue.I;
        }

        BuiltinFunctions.SubstrRange(ref p1, ref p2, source.Length);
        if (p1 >= source.Length)
        {
            result.SetStringSpan(ReadOnlySpan<byte>.Empty);
            return true;
        }
        int offset = (int)p1;
        int count = (int)Math.Min(p2, source.Length - offset);
        result.SetStringSpan(source.Slice(offset, count));
        return true;
    }

    private static bool TryFastUtf8Replace(Mem[] registers, int argumentBase,
        ref Mem result)
    {
        ref Mem value = ref registers[argumentBase];
        if ((value.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return true;
        }

        ref Mem fromValue = ref registers[argumentBase + 1];
        ref Mem toValue = ref registers[argumentBase + 2];
        if ((value.Flags & MemFlags.Str) == 0 || value.Z == null ||
            ((fromValue.Flags & MemFlags.Null) == 0 &&
             ((fromValue.Flags & MemFlags.Str) == 0 || fromValue.Z == null)) ||
            ((toValue.Flags & MemFlags.Null) == 0 &&
             ((toValue.Flags & MemFlags.Str) == 0 || toValue.Z == null)))
        {
            return false;
        }

        if ((fromValue.Flags & MemFlags.Null) != 0 || (toValue.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return true;
        }

        ReadOnlySpan<byte> source = value.Z.AsSpan(0, value.N);
        ReadOnlySpan<byte> from = (fromValue.Flags & MemFlags.Null) != 0
            ? ReadOnlySpan<byte>.Empty
            : fromValue.Z!.AsSpan(0, fromValue.N);
        ReadOnlySpan<byte> to = (toValue.Flags & MemFlags.Null) != 0
            ? ReadOnlySpan<byte>.Empty
            : toValue.Z!.AsSpan(0, toValue.N);
        if (from.IsEmpty)
        {
            result.SetStringSpan(source);
            return true;
        }

        int matches = 0;
        ReadOnlySpan<byte> remaining = source;
        while (true)
        {
            int match = remaining.IndexOf(from);
            if (match < 0) break;
            matches++;
            remaining = remaining[(match + from.Length)..];
        }
        if (matches == 0)
        {
            result.SetStringSpan(source);
            return true;
        }

        int outputLength;
        try
        {
            outputLength = checked(source.Length + matches * (to.Length - from.Length));
        }
        catch (OverflowException)
        {
            return false;
        }

        byte[]? rented = null;
        Span<byte> output = outputLength <= 256
            ? stackalloc byte[outputLength]
            : (rented = ArrayPool<byte>.Shared.Rent(outputLength)).AsSpan(0, outputLength);
        try
        {
            int sourceOffset = 0;
            int outputOffset = 0;
            while (sourceOffset < source.Length)
            {
                int match = source[sourceOffset..].IndexOf(from);
                if (match < 0) break;
                source.Slice(sourceOffset, match).CopyTo(output[outputOffset..]);
                outputOffset += match;
                to.CopyTo(output[outputOffset..]);
                outputOffset += to.Length;
                sourceOffset += match + from.Length;
            }
            source[sourceOffset..].CopyTo(output[outputOffset..]);
            result.SetStringSpan(output);
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
        return true;
    }

    private void ExecuteAggregateStep(ref VdbeOp op, Mem[] registers)
    {
        int argumentCount = op.P1;
        int argumentBase = op.P2;
        int accumulatorRegister = op.P3;

        var function = op.P4.FuncCache;
        if (function == null)
        {
            function = FunctionRegistry.LookupAggregate(op.P4.Z);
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
            function = FunctionRegistry.LookupAggregate(op.P4.Z);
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

        bool keepsState = op.Opcode == Opcode.AggValue;
        if (TryFinalAggFast(function.AggFastKind, context, ref registers[resultRegister]))
        {
            if (rentedForFinalOnly)
                AggregateContextPool.Return(context);
            else if (!keepsState)
                RemoveAgg(accumulatorRegister);
            return;
        }

        _frame.FunctionContext.Reset(registers, resultRegister, 0);
        function.Final(context, _frame.FunctionContext);

        if (rentedForFinalOnly)
            AggregateContextPool.Return(context);
        else if (!keepsState)
            RemoveAgg(accumulatorRegister);
    }
}
