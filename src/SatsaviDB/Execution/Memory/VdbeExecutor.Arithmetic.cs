using System.Runtime.CompilerServices;
using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ArithOp(in Mem a, in Mem b, ref Mem res, char op)
    {
        if (((a.Flags | b.Flags) & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        const MemFlags intFlags = MemFlags.Int | MemFlags.IntReal;
        if ((a.Flags & intFlags) != 0 && (b.Flags & intFlags) != 0)
        {
            if (!TryIntegerArith(a.I, b.I, op, ref res))
                RealArith(a.I, b.I, op, ref res);
            return;
        }

        bool aInt = ArithmeticOperand(in a, out long ia, out double da);
        bool bInt = ArithmeticOperand(in b, out long ib, out double db);
        if (aInt && bInt && TryIntegerArith(ia, ib, op, ref res))
            return;
        if (op == '%')
            RealRemainder(in a, in b, ref res);
        else
            RealArith(da, db, op, ref res);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DivideOp(in Mem a, in Mem b, ref Mem res) => ArithOp(in a, in b, ref res, '/');

    private static void BitwiseOp(in Mem left, in Mem right, ref Mem result, Opcode op)
    {
        if (((left.Flags | right.Flags) & MemFlags.Null) != 0)
        {
            result.SetNull();
            return;
        }

        long a = IntVal(left);
        long b = IntVal(right);
        result.SetInt64(op switch
        {
            Opcode.BitAnd => a & b,
            Opcode.BitOr => a | b,
            Opcode.ShiftLeft => ShiftLeft(a, b),
            _ => ShiftRight(a, b),
        });
    }

    private static void BitNotOp(in Mem operand, ref Mem result)
    {
        if ((operand.Flags & MemFlags.Null) != 0)
            result.SetNull();
        else
            result.SetInt64(~IntVal(operand));
    }

    private static long ShiftLeft(long value, long count)
    {
        if (count < 0)
            return count == long.MinValue ? ShiftRight(value, long.MaxValue) : ShiftRight(value, -count);
        return count >= 64 ? 0 : value << (int)count;
    }

    private static long ShiftRight(long value, long count)
    {
        if (count < 0)
            return count == long.MinValue ? 0 : ShiftLeft(value, -count);
        return count >= 64 ? value >> 63 : value >> (int)count;
    }

    private static bool TryIntegerArith(long a, long b, char op, ref Mem res)
    {
        long r;
        switch (op)
        {
            case '+':
                r = unchecked(a + b);
                if (((a ^ r) & (b ^ r)) < 0)
                    return false;
                break;
            case '-':
                r = unchecked(a - b);
                if (((a ^ b) & (a ^ r)) < 0)
                    return false;
                break;
            case '*':
                long high = System.Math.BigMul(a, b, out long low);
                if (high != (low >> 63))
                    return false;
                r = low;
                break;
            case '/':
                if (b == 0)
                {
                    res.SetNull();
                    return true;
                }
                if (a == long.MinValue && b == -1)
                    return false;
                r = a / b;
                break;
            case '%':
                if (b == 0)
                {
                    res.SetNull();
                    return true;
                }
                r = b == -1 ? 0 : a % b;
                break;
            default:
                r = 0;
                break;
        }

        res.SetInt64(r);
        return true;
    }

    private static void RealArith(double a, double b, char op, ref Mem res)
    {
        double r;
        switch (op)
        {
            case '+': r = a + b; break;
            case '-': r = a - b; break;
            case '*': r = a * b; break;
            case '/':
                if (b == 0)
                {
                    res.SetNull();
                    return;
                }
                r = a / b;
                break;
            case '%':
                long ia = SqlNumericText.RealToInt64(a);
                long ib = SqlNumericText.RealToInt64(b);
                if (ib == 0)
                {
                    res.SetNull();
                    return;
                }
                r = ib == -1 ? 0 : ia % ib;
                break;
            default:
                r = 0;
                break;
        }

        if (double.IsNaN(r))
            res.SetNull();
        else
            res.SetDouble(r);
    }

    private static bool ArithmeticOperand(in Mem m, out long integer, out double real)
    {
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            integer = m.I;
            real = m.I;
            return true;
        }
        if ((m.Flags & MemFlags.Real) != 0)
        {
            integer = 0;
            real = m.R;
            return false;
        }
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0 && m.Z != null)
            return TextNumericValue(m.Z.AsSpan(0, m.N), out integer, out real);

        integer = 0;
        real = 0;
        return true;
    }

    private static bool TextNumericValue(System.ReadOnlySpan<byte> text, out long integer, out double real)
    {
        switch (SqlNumericText.ClassifyText(text, out integer, out real))
        {
            case SqlNumericKind.Integer:
                return true;
            case SqlNumericKind.Real:
                return false;
        }

        if (TryIntegerPrefix(text, out integer, out int end, out bool hasDigits) && !StartsRealSuffix(text, end, hasDigits))
        {
            real = integer;
            return true;
        }

        integer = 0;
        real = SqlNumericText.PrefixDouble(text);
        return false;
    }

    private static bool StartsRealSuffix(System.ReadOnlySpan<byte> text, int end, bool hasDigits)
    {
        if (end >= text.Length)
            return false;
        if (text[end] == (byte)'.')
            return hasDigits || (end + 1 < text.Length && text[end + 1] >= (byte)'0' && text[end + 1] <= (byte)'9');
        if (!hasDigits || (text[end] != (byte)'e' && text[end] != (byte)'E'))
            return false;
        int i = end + 1;
        if (i < text.Length && (text[i] == (byte)'+' || text[i] == (byte)'-'))
            i++;
        return i < text.Length && text[i] >= (byte)'0' && text[i] <= (byte)'9';
    }

    private static bool TryIntegerPrefix(System.ReadOnlySpan<byte> text, out long value, out int end, out bool hasDigits)
    {
        int i = 0;
        while (i < text.Length && (text[i] == (byte)' ' || (text[i] >= 9 && text[i] <= 13)))
            i++;
        bool negative = false;
        if (i < text.Length && (text[i] == (byte)'-' || text[i] == (byte)'+'))
        {
            negative = text[i] == (byte)'-';
            i++;
        }

        ulong magnitude = 0;
        bool overflow = false;
        int digitStart = i;
        for (; i < text.Length && text[i] >= (byte)'0' && text[i] <= (byte)'9'; i++)
        {
            if (magnitude > ((ulong)long.MaxValue + 1) / 10)
                overflow = true;
            else
                magnitude = magnitude * 10 + (ulong)(text[i] - '0');
        }

        end = i;
        hasDigits = i > digitStart;
        value = 0;
        if (overflow || (negative ? magnitude > (ulong)long.MaxValue + 1 : magnitude > long.MaxValue))
            return false;

        value = negative ? unchecked((long)(0 - magnitude)) : (long)magnitude;
        return true;
    }

    private static long IntegerPrefix(System.ReadOnlySpan<byte> text)
    {
        if (TryIntegerPrefix(text, out long value, out _, out _))
            return value;
        return text.TrimStart(" \t\n\v\f\r"u8)[0] == (byte)'-' ? long.MinValue : long.MaxValue;
    }

    private static void RealRemainder(in Mem dividend, in Mem divisor, ref Mem result)
    {
        long left = IntVal(in dividend);
        long right = IntVal(in divisor);
        if (right == 0)
            result.SetNull();
        else
            result.SetDouble(right == -1 ? 0 : left % right);
    }

    private static void NegateValue(in Mem source, ref Mem target)
    {
        if ((source.Flags & MemFlags.Null) != 0)
        {
            target.SetNull();
            return;
        }

        bool isInt = ArithmeticOperand(in source, out long integer, out double real);
        if (isInt && integer != long.MinValue)
            target.SetInt64(-integer);
        else
            target.SetDouble(-real);
    }

    private static void CastValue(ref Mem m, char affinity)
    {
        if ((m.Flags & MemFlags.Null) != 0)
            return;

        bool isText = (m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0;
        switch (affinity)
        {
            case 'D':
                if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
                    return;
                if ((m.Flags & MemFlags.Real) != 0)
                    m.SetInt64(SqlNumericText.RealToInt64(m.R));
                else if (isText)
                    m.SetInt64(m.Z == null ? 0 : SqlNumericText.PrefixInt64(m.Z.AsSpan(0, m.N)));
                return;
            case 'E':
                if ((m.Flags & MemFlags.Real) != 0 && (m.Flags & (MemFlags.Str | MemFlags.Blob)) == 0)
                    return;
                if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
                    m.SetDouble(m.I);
                else if (isText)
                    m.SetDouble(m.Z == null ? 0.0 : SqlNumericText.PrefixDouble(m.Z.AsSpan(0, m.N)));
                return;
            case 'C':
                if (!isText)
                    return;
                if (TextNumericValue(m.Z == null ? default : m.Z.AsSpan(0, m.N), out long integer, out double real))
                    m.SetInt64(integer);
                else if (real >= -9223372036854775808.0 && real < 9223372036854775808.0 && System.Math.Floor(real) == real)
                    m.SetInt64((long)real);
                else
                    m.SetDouble(real);
                return;
            case 'B':
                if ((m.Flags & MemFlags.Blob) != 0 && (m.Flags & MemFlags.Str) == 0)
                {
                    m.Flags = (m.Flags & ~MemFlags.Blob) | MemFlags.Str;
                    m.Enc = TextEncoding.Utf8;
                }
                else
                {
                    VdbeMem.ApplyAffinity(ref m, Affinity.Text, TextEncoding.Utf8);
                }
                return;
            default:
                if ((m.Flags & MemFlags.Blob) != 0)
                    return;
                if ((m.Flags & MemFlags.Str) == 0)
                    VdbeMem.Stringify(ref m, TextEncoding.Utf8);
                m.Flags = (m.Flags & ~(MemFlags.Str | MemFlags.Term)) | MemFlags.Blob;
                return;
        }
    }
}
