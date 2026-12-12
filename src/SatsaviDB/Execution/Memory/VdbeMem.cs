using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Functions;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal static class TextEncoding
{
    public const byte Utf8 = 1;
    public const byte Utf16Le = 2;
    public const byte Utf16Be = 3;
}

internal enum Affinity : byte
{
    Blob = (byte)'A',
    Text = (byte)'B',
    Numeric = (byte)'C',
    Integer = (byte)'D',
    Real = (byte)'E',
    Flexible = (byte)'F',
    None = 0,
}

internal static class VdbeMem
{
    [ThreadStatic]
    private static Dictionary<ulong, byte[]>? s_shortTextCache;
    [ThreadStatic]
    private static ulong[]? s_shortTextSeen;

    internal static readonly Action<object?> s_returnByteArrayToPool =
        static _ => { };

    internal static readonly Action<object?> s_returnByteArrayToSharedPool =
        static obj => ArrayPool<byte>.Shared.Return((byte[])obj!);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNull(Mem m) => (m.Flags & MemFlags.Null) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsInt(Mem m) => (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsReal(Mem m) => (m.Flags & MemFlags.Real) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsStr(Mem m) => (m.Flags & MemFlags.Str) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBlob(Mem m) => (m.Flags & MemFlags.Blob) != 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNumeric(Mem m) => (m.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0;

    public static bool ToInteger(Mem m, out long val)
    {
        if ((m.Flags & MemFlags.Int) != 0) { val = m.I; return true; }
        if ((m.Flags & MemFlags.IntReal) != 0) { val = m.I; return true; }
        if ((m.Flags & MemFlags.Real) != 0)
        {
            val = (long)m.R;
            if ((double)val == m.R) return true;
            return false;
        }
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            var span = m.Z.AsSpan(0, m.N).Trim((byte)' ');
            if (Utf8Parser.TryParse(span, out long lv, out _)) { val = lv; return true; }
            if (Utf8Parser.TryParse(span, out double dv, out _))
            {
                val = (long)dv;
                return (double)val == dv;
            }
        }
        val = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Integerify(ref Mem m)
    {
        if ((m.Flags & MemFlags.Int) != 0) return;
        if (ToInteger(m, out long v)) m.SetInt64(v);
        else m.SetInt64(0);
    }

    public static bool ToReal(Mem m, out double val)
    {
        if ((m.Flags & MemFlags.Real) != 0) { val = m.R; return true; }
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) { val = (double)m.I; return true; }
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            var span = m.Z.AsSpan(0, m.N).Trim((byte)' ');
            if (Utf8Parser.TryParse(span, out val, out _)) return true;
        }
        val = 0.0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Realify(ref Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return;
        if (ToReal(m, out double v)) m.SetDouble(v);
        else m.SetDouble(0.0);
    }

    public static void Stringify(ref Mem m, byte enc = TextEncoding.Utf8)
    {
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0) return;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            Span<byte> tmp = stackalloc byte[24];
            if (Utf8Formatter.TryFormat(m.I, tmp, out int written))
            {
                byte[] bytes = ArrayPool<byte>.Shared.Rent(written);
                tmp.Slice(0, written).CopyTo(bytes);
                m.Release();
                m.Z = bytes;
                m.N = written;
                m.XDel = s_returnByteArrayToSharedPool;
                m.Flags = (m.Flags & ~MemFlags.TypeMask) | MemFlags.Str | MemFlags.Term | MemFlags.Dyn;
                m.Enc = TextEncoding.Utf8;
                return;
            }
            SetStringFromSystemString(ref m, m.I.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else if ((m.Flags & MemFlags.Real) != 0)
        {
            FormatDoubleInto(ref m, m.R);
        }
        else
        {
            SetStringFromSystemString(ref m, string.Empty);
        }
    }

    private static void FormatDoubleInto(ref Mem m, double v)
    {
        Span<byte> tmp = stackalloc byte[MaxFormattedDoubleLength];
        int written = FormatDouble(v, tmp);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(written);
        tmp.Slice(0, written).CopyTo(bytes);
        m.Release();
        m.Z = bytes;
        m.N = written;
        m.XDel = s_returnByteArrayToSharedPool;
        m.Flags = (m.Flags & ~MemFlags.TypeMask) | MemFlags.Str | MemFlags.Term | MemFlags.Dyn;
        m.Enc = TextEncoding.Utf8;
    }

    private static void SetStringFromSystemString(ref Mem m, string s)
    {
        byte[] bytes = Utf8BufferPool.EncodeToHybrid(s);
        m.Release();
        m.Z = bytes;
        m.N = bytes.Length;
        m.Flags = (m.Flags & ~MemFlags.TypeMask) | MemFlags.Str | MemFlags.Term;
        m.Enc = TextEncoding.Utf8;
    }

    internal const int MaxFormattedDoubleLength = 40;

    internal static string FormatDouble(double v)
    {
        Span<byte> buf = stackalloc byte[MaxFormattedDoubleLength];
        int written = FormatDouble(v, buf);
        return System.Text.Encoding.ASCII.GetString(buf.Slice(0, written));
    }

    internal static int FormatDouble(double v, Span<byte> dest)
    {
        if (double.IsNaN(v))
            return WriteAscii("NaN", dest);
        if (double.IsInfinity(v))
            return WriteAscii(v > 0 ? "Inf" : "-Inf", dest);
        if (v == 0.0)
            return WriteAscii("0.0", dest);

        Span<byte> digits = stackalloc byte[MaxFormattedDoubleLength];
        Utf8Formatter.TryFormat(v, digits, out int length, new StandardFormat('G', 15));
        int exponentAt = digits.Slice(0, length).IndexOf((byte)'E');
        int mantissaLength = exponentAt < 0 ? length : exponentAt;
        bool hasPoint = digits.Slice(0, mantissaLength).IndexOf((byte)'.') >= 0;

        int n = 0;
        digits.Slice(0, mantissaLength).CopyTo(dest);
        n += mantissaLength;
        if (!hasPoint)
        {
            dest[n++] = (byte)'.';
            dest[n++] = (byte)'0';
        }
        if (exponentAt >= 0)
        {
            dest[n++] = (byte)'e';
            ReadOnlySpan<byte> exponent = digits.Slice(exponentAt + 1, length - exponentAt - 1);
            exponent.CopyTo(dest.Slice(n));
            n += exponent.Length;
        }
        return n;
    }

    private static int WriteAscii(string text, Span<byte> dest)
    {
        for (int i = 0; i < text.Length; i++)
            dest[i] = (byte)text[i];
        return text.Length;
    }

    public static void ApplyAffinity(ref Mem m, Affinity aff, byte enc)
    {
        switch (aff)
        {
            case Affinity.Text:
                if ((m.Flags & MemFlags.Str) == 0 && (m.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0)
                    Stringify(ref m, enc);
                break;

            case Affinity.Numeric:
            case Affinity.Integer:
            case Affinity.Real:
                ApplyNumericAffinity(ref m);
                break;
        }
    }

    public static void ApplyStorageAffinity(ref Mem m, Affinity aff, byte enc)
    {
        ApplyAffinity(ref m, aff, enc);
        if (aff == Affinity.Real && (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            m.SetDouble(m.I);
    }

    private static void ApplyNumericAffinity(ref Mem m)
    {
        if ((m.Flags & MemFlags.Int) != 0)
            return;
        if ((m.Flags & MemFlags.IntReal) != 0)
        {
            m.SetInt64(m.I);
            return;
        }
        if ((m.Flags & MemFlags.Real) != 0)
        {
            ApplyIntegerAffinity(ref m);
            return;
        }
        if ((m.Flags & MemFlags.Str) == 0 || (m.Flags & MemFlags.Blob) != 0 || m.Z == null)
            return;

        switch (SqlNumericText.ClassifyText(m.Z.AsSpan(0, m.N), out long integer, out double real))
        {
            case SqlNumericKind.Integer:
                m.SetInt64(integer);
                break;
            case SqlNumericKind.Real:
                m.SetDouble(real);
                ApplyIntegerAffinity(ref m);
                break;
        }
    }

    private static void ApplyIntegerAffinity(ref Mem m)
    {
        double value = m.R;
        if (value > -9223372036854775808.0 && value < 9223372036854775808.0)
        {
            long integer = (long)value;
            if (integer != long.MinValue && integer != long.MaxValue && integer == value)
                m.SetInt64(integer);
        }
    }

    public static int Compare(in Mem lhs, in Mem rhs, string? pColl)
    {
        bool lNull = (lhs.Flags & MemFlags.Null) != 0;
        bool rNull = (rhs.Flags & MemFlags.Null) != 0;
        if (lNull || rNull)
        {
            if (lNull && rNull) return 0;
            if (lNull) return -1;
            return 1;
        }

        MemFlags lf = lhs.Flags & MemFlags.TypeMask;
        MemFlags rf = rhs.Flags & MemFlags.TypeMask;

        bool lNum = (lhs.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0;
        bool rNum = (rhs.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0;

        if (lNum && rNum)
            return CompareNumbers(in lhs, in rhs);

        if (lNum && !rNum) return -1;
        if (!lNum && rNum) return 1;

        if ((lf & MemFlags.Str) != 0 && (rf & MemFlags.Str) != 0)
        {
            if (lhs.Z == null || rhs.Z == null) return lhs.N - rhs.N;
            return CompareText(lhs.Z.AsSpan(0, lhs.N), rhs.Z.AsSpan(0, rhs.N), pColl);
        }

        if ((lf & MemFlags.Blob) != 0 && (rf & MemFlags.Blob) != 0)
        {
            if (lhs.Z == null || rhs.Z == null) return lhs.N - rhs.N;
            return lhs.Z.AsSpan(0, lhs.N).SequenceCompareTo(rhs.Z.AsSpan(0, rhs.N));
        }

        if ((lf & MemFlags.Str) != 0) return -1;
        if ((rf & MemFlags.Str) != 0) return 1;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareNumbers(in Mem lhs, in Mem rhs)
    {
        bool lInt = (lhs.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool rInt = (rhs.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (lInt && rInt) return lhs.I.CompareTo(rhs.I);
        if (lInt) return CompareIntegerToReal(lhs.I, rhs.R);
        if (rInt) return -CompareIntegerToReal(rhs.I, lhs.R);
        return lhs.R.CompareTo(rhs.R);
    }

    public static int CompareIntegerToReal(long integer, double real)
    {
        if (double.IsNaN(real)) return 1;
        if (real < -9223372036854775808.0) return 1;
        if (real >= 9223372036854775808.0) return -1;
        long truncated = (long)real;
        if (integer < truncated) return -1;
        if (integer > truncated) return 1;
        double asReal = integer;
        if (real < asReal) return 1;
        if (real > asReal) return -1;
        return 0;
    }

    public static int CompareText(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, string? collation)
    {
        if (collation == null)
            return left.SequenceCompareTo(right);
        if (string.Equals(collation, "NOCASE", StringComparison.OrdinalIgnoreCase))
            return NoCaseCompare(left, right);
        if (string.Equals(collation, "RTRIM", StringComparison.OrdinalIgnoreCase))
            return left.TrimEnd((byte)' ').SequenceCompareTo(right.TrimEnd((byte)' '));
        return left.SequenceCompareTo(right);
    }

    public static int CompareWithAffinity(in Mem lhs, in Mem rhs, Affinity affinity, string? collation)
    {
        if (affinity >= Affinity.Numeric)
        {
            bool lConverted = TryNumericView(in lhs, out Mem lNumber);
            bool rConverted = TryNumericView(in rhs, out Mem rNumber);
            if (lConverted && rConverted)
                return Compare(in lNumber, in rNumber, collation);
            if (lConverted)
                return Compare(in lNumber, in rhs, collation);
            if (rConverted)
                return Compare(in lhs, in rNumber, collation);
            return Compare(in lhs, in rhs, collation);
        }

        if (affinity != Affinity.Text)
            return Compare(in lhs, in rhs, collation);

        bool lText = (lhs.Flags & MemFlags.Str) != 0;
        bool rText = (rhs.Flags & MemFlags.Str) != 0;
        if (lText == rText)
            return Compare(in lhs, in rhs, collation);

        Span<byte> buffer = stackalloc byte[MaxFormattedDoubleLength];
        if (lText && TryFormatNumber(in rhs, buffer, out int written))
            return CompareText(lhs.Z == null ? default : lhs.Z.AsSpan(0, lhs.N), buffer.Slice(0, written), collation);
        if (rText && TryFormatNumber(in lhs, buffer, out written))
            return CompareText(buffer.Slice(0, written), rhs.Z == null ? default : rhs.Z.AsSpan(0, rhs.N), collation);
        return Compare(in lhs, in rhs, collation);
    }

    private static bool TryNumericView(in Mem value, out Mem number)
    {
        number = default;
        if ((value.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real | MemFlags.Str | MemFlags.Blob)) != MemFlags.Str || value.Z == null)
            return false;
        switch (SqlNumericText.ClassifyText(value.Z.AsSpan(0, value.N), out long integer, out double real))
        {
            case SqlNumericKind.Integer:
                number.Flags = MemFlags.Int;
                number.I = integer;
                return true;
            case SqlNumericKind.Real:
                number.Flags = MemFlags.Real;
                number.R = real;
                return true;
            default:
                return false;
        }
    }

    private static bool TryFormatNumber(in Mem value, Span<byte> destination, out int written)
    {
        written = 0;
        if ((value.Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
            return false;
        if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return Utf8Formatter.TryFormat(value.I, destination, out written);
        if ((value.Flags & MemFlags.Real) != 0)
        {
            written = FormatDouble(value.R, destination);
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NoCaseCompare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            byte ab = a[i], bb = b[i];
            if (ab >= (byte)'A' && ab <= (byte)'Z') ab |= 0x20;
            if (bb >= (byte)'A' && bb <= (byte)'Z') bb |= 0x20;
            int d = ab - bb;
            if (d != 0) return d;
        }
        return a.Length - b.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareBytes(byte[] a, int aOff, int aLen,
                                    byte[] b, int bOff, int bLen)
    {
        int len = Math.Min(aLen, bLen);
        for (int i = 0; i < len; i++)
        {
            int d = a[aOff + i] - b[bOff + i];
            if (d != 0) return d;
        }
        return aLen - bLen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint SerialType(Mem m, int fileFormat)
    {
        if ((m.Flags & MemFlags.Null) != 0) return 0;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            long v = m.I;
            if (v == 0) return 8;
            if (v == 1 && fileFormat >= 4) return 9;
            if (v >= -128 && v <= 127) return 1;
            if (v >= -32768 && v <= 32767) return 2;
            if (v >= -(1 << 23) && v <= (1 << 23) - 1) return 3;
            if (v >= int.MinValue && v <= int.MaxValue) return 4;
            if (v >= -(1L << 39) && v <= (1L << 39) - 1) return 5;
            if (v >= -(1L << 47) && v <= (1L << 47) - 1) return 6;
            return 6;
        }
        if ((m.Flags & MemFlags.Real) != 0) return 7;
        if ((m.Flags & MemFlags.Str) != 0) return (uint)(m.N * 2 + 13);
        if ((m.Flags & MemFlags.Blob) != 0)
        {
            int n = m.N + ((m.Flags & MemFlags.Zero) != 0 ? m.NZero : 0);
            return (uint)(n * 2 + 12);
        }
        return 0;
    }

    private static ReadOnlySpan<byte> SerialTypeLenTable => new byte[12]
    {
        0, 1, 2, 3, 4, 6, 8, 8, 0, 0, 0, 0
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SerialTypeLen(uint st)
    {
        if (st >= 12) return (int)((st - 12) >> 1);
        return SerialTypeLenTable[(int)st];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SerialPut(Span<byte> buf, Mem m, uint serialType)
    {
        if (serialType == 0 || serialType == 8 || serialType == 9) return 0;
        if (serialType <= 6)
        {
            long v = m.I;
            int n = SerialTypeLen(serialType);

            for (int i = n - 1; i >= 0; i--)
            {
                buf[i] = (byte)(v & 0xff);
                v >>= 8;
            }
            return n;
        }
        if (serialType == 7)
        {
            long bits = BitConverter.DoubleToInt64Bits(m.R);
            BinaryPrimitives.WriteInt64BigEndian(buf, bits);
            return 8;
        }

        int len = SerialTypeLen(serialType);
        if (m.Z != null && len > 0)
        {
            m.Z.AsSpan(0, Math.Min(len, m.N)).CopyTo(buf);
            if (len > m.N && (m.Flags & MemFlags.Zero) != 0)
                buf[m.N..len].Clear();
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SerialGet(ReadOnlySpan<byte> buf, uint serialType, ref Mem m)
    {
        switch (serialType)
        {
            case 0: m.SetNull(); return 0;
            case 1:
                if (buf.Length < 1) { m.SetNull(); return 0; }
                m.SetInt64((sbyte)buf[0]); return 1;
            case 2:
                if (buf.Length < 2) { m.SetNull(); return 0; }
                m.SetInt64(BinaryPrimitives.ReadInt16BigEndian(buf)); return 2;
            case 3:
                {
                    if (buf.Length < 3) { m.SetNull(); return 0; }
                    long v = ((sbyte)buf[0] << 16) | (buf[1] << 8) | buf[2];
                    m.SetInt64(v); return 3;
                }
            case 4:
                if (buf.Length < 4) { m.SetNull(); return 0; }
                m.SetInt64(BinaryPrimitives.ReadInt32BigEndian(buf)); return 4;
            case 5:
                {
                    if (buf.Length < 6) { m.SetNull(); return 0; }
                    long v = ((long)(sbyte)buf[0] << 40) | ((long)buf[1] << 32)
                           | ((long)buf[2] << 24) | ((long)buf[3] << 16)
                           | ((long)buf[4] << 8) | buf[5];
                    m.SetInt64(v); return 6;
                }
            case 6:
                if (buf.Length < 8) { m.SetNull(); return 0; }
                m.SetInt64(BinaryPrimitives.ReadInt64BigEndian(buf)); return 8;
            case 7:
                {
                    if (buf.Length < 8) { m.SetNull(); return 0; }
                    long bits = BinaryPrimitives.ReadInt64BigEndian(buf);
                    m.SetDouble(BitConverter.Int64BitsToDouble(bits));
                    return 8;
                }
            case 8: m.SetInt64(0); return 0;
            case 9: m.SetInt64(1); return 0;
        }

        int len = SerialTypeLen(serialType);
        if (len > buf.Length)
        {
            m.SetNull();
            return 0;
        }

        if (len > 0)
        {
            if ((serialType & 1) != 0)
                SetDecodedText(ref m, buf[..len]);
            else
                m.SetBlobSpan(buf[..len]);
        }
        else
        {
            if ((serialType & 1) != 0) m.SetString(Array.Empty<byte>(), 0);
            else m.SetBlob(Array.Empty<byte>(), 0);
        }
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetDecodedText(ref Mem m, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            m.SetString(Array.Empty<byte>(), 0);
            return;
        }
        const int MaxCachedBytes = 64;
        const int MaxCachedValues = 1024;
        if (data.Length > MaxCachedBytes)
        {
            m.SetStringSpan(data);
            return;
        }

        ulong key = ShortTextKey(data);
        var cache = s_shortTextCache ??= new Dictionary<ulong, byte[]>(128);
        if (cache.TryGetValue(key, out var cached) && cached.AsSpan().SequenceEqual(data))
        {
            m.Release();
            m.Z = cached;
            m.N = cached.Length;
            m.Flags = MemFlags.Str | MemFlags.Static | MemFlags.Term;
            m.Enc = TextEncoding.Utf8;
            return;
        }

        var seen = s_shortTextSeen ??= new ulong[1024];
        int seenSlot = (int)key & (seen.Length - 1);
        if (seen[seenSlot] != key)
        {
            seen[seenSlot] = key;
            m.SetStringSpan(data);
            return;
        }

        var copy = data.ToArray();
        if (cache.Count >= MaxCachedValues)
            cache.Clear();
        cache[key] = copy;
        m.Release();
        m.Z = copy;
        m.N = copy.Length;
        m.Flags = MemFlags.Str | MemFlags.Static | MemFlags.Term;
        m.Enc = TextEncoding.Utf8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShortTextKey(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037UL ^ (uint)data.Length;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 1099511628211UL;
        }
        return hash == 0 ? 1UL : hash;
    }
}
