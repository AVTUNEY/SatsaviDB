using System;
using System.Globalization;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal enum SqlNumericKind
{
    None,
    Integer,
    Real,
}

internal static class SqlNumericText
{
    public static double ValueDouble(in Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0 && m.Z != null)
            return PrefixDouble(m.Z.AsSpan(0, m.N));
        return 0.0;
    }

    public static long ValueInt64(in Mem m)
    {
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return RealToInt64(m.R);
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0 && m.Z != null)
            return PrefixInt64(m.Z.AsSpan(0, m.N));
        return 0;
    }

    public static SqlNumericKind NumericType(in Mem m, out long integer, out double real)
    {
        integer = 0;
        real = 0.0;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            integer = m.I;
            real = m.I;
            return SqlNumericKind.Integer;
        }
        if ((m.Flags & MemFlags.Real) != 0)
        {
            real = m.R;
            return SqlNumericKind.Real;
        }
        if ((m.Flags & MemFlags.Str) == 0 || m.Z == null)
            return SqlNumericKind.None;
        return ClassifyText(m.Z.AsSpan(0, m.N), out integer, out real);
    }

    public static long RealToInt64(double r)
    {
        if (double.IsNaN(r)) return 0;
        if (r <= long.MinValue) return long.MinValue;
        if (r >= long.MaxValue) return long.MaxValue;
        return (long)r;
    }

    public static double PrefixDouble(ReadOnlySpan<byte> text)
    {
        int start = SkipSpaces(text, 0);
        int end = ScanNumber(text, start, out _);
        return end == start ? 0.0 : ParseDouble(text.Slice(start, end - start));
    }

    public static long PrefixInt64(ReadOnlySpan<byte> text)
    {
        int i = SkipSpaces(text, 0);
        bool negative = false;
        if (i < text.Length && (text[i] == (byte)'-' || text[i] == (byte)'+'))
        {
            negative = text[i] == (byte)'-';
            i++;
        }

        ulong magnitude = 0;
        bool overflow = false;
        for (; i < text.Length && IsDigit(text[i]); i++)
        {
            if (magnitude > (ulong.MaxValue - 9) / 10)
            {
                overflow = true;
                continue;
            }
            magnitude = magnitude * 10 + (ulong)(text[i] - '0');
        }

        if (negative)
            return overflow || magnitude > (ulong)long.MaxValue + 1 ? long.MinValue : (long)(0 - magnitude);
        return overflow || magnitude > long.MaxValue ? long.MaxValue : (long)magnitude;
    }

    public static SqlNumericKind ClassifyText(ReadOnlySpan<byte> text, out long integer, out double real)
    {
        integer = 0;
        real = 0.0;
        int start = SkipSpaces(text, 0);
        int end = ScanNumber(text, start, out bool isInteger);
        if (end == start || SkipSpaces(text, end) != text.Length)
            return SqlNumericKind.None;

        ReadOnlySpan<byte> number = text.Slice(start, end - start);
        if (isInteger && long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out integer))
        {
            real = integer;
            return SqlNumericKind.Integer;
        }
        real = ParseDouble(number);
        return SqlNumericKind.Real;
    }

    private static int ScanNumber(ReadOnlySpan<byte> text, int start, out bool isInteger)
    {
        isInteger = true;
        int i = start;
        if (i < text.Length && (text[i] == (byte)'-' || text[i] == (byte)'+'))
            i++;
        int digits = 0;
        while (i < text.Length && IsDigit(text[i])) { i++; digits++; }
        if (i < text.Length && text[i] == (byte)'.')
        {
            int afterPoint = i + 1;
            int fraction = 0;
            while (afterPoint < text.Length && IsDigit(text[afterPoint])) { afterPoint++; fraction++; }
            if (digits + fraction > 0)
            {
                isInteger = false;
                i = afterPoint;
                digits += fraction;
            }
        }
        if (digits == 0)
            return start;
        if (i < text.Length && (text[i] == (byte)'e' || text[i] == (byte)'E'))
        {
            int e = i + 1;
            if (e < text.Length && (text[e] == (byte)'-' || text[e] == (byte)'+'))
                e++;
            if (e < text.Length && IsDigit(text[e]))
            {
                while (e < text.Length && IsDigit(text[e])) e++;
                isInteger = false;
                i = e;
            }
        }
        return i;
    }

    private static double ParseDouble(ReadOnlySpan<byte> number)
        => double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static int SkipSpaces(ReadOnlySpan<byte> text, int i)
    {
        while (i < text.Length && IsSpace(text[i])) i++;
        return i;
    }

    private static bool IsSpace(byte b) => b == (byte)' ' || (b >= 9 && b <= 13);

    private static bool IsDigit(byte b) => b >= (byte)'0' && b <= (byte)'9';
}
