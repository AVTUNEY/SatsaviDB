using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    [ThreadStatic]
    private static Dictionary<long, string>? _intMemStringCache;

    [ThreadStatic]
    private static Dictionary<string, string>? _textMemStringCache;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Mem[] RentArgsBuf(int n)
        => _frame.RentFunctionArguments(n);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>
        s_utf8Cache = new(StringComparer.Ordinal);

    private static Mem StringMem(string s)
    {
        var bytes = s_utf8Cache.GetOrAdd(s, static k => Encoding.UTF8.GetBytes(k));
        return new Mem { Flags = MemFlags.Str | MemFlags.Static, Z = bytes, N = bytes.Length };
    }

    private static string CacheIntMemString(long value)
    {
        var cache = _intMemStringCache ??= new Dictionary<long, string>(capacity: 256);
        if (cache.TryGetValue(value, out var cached))
            return cached;

        Span<char> buf = stackalloc char[22];
        buf[0] = 'I';
        value.TryFormat(buf[1..], out int written);
        var str = new string(buf[0..(written + 1)]);
        if (cache.Count >= 4096)
            cache.Clear();
        cache[value] = str;
        return str;
    }

    private static string CacheTextMemString(string value)
    {
        var cache = _textMemStringCache ??= new Dictionary<string, string>(capacity: 64, StringComparer.Ordinal);
        if (cache.TryGetValue(value, out var cached))
            return cached;

        var str = "S" + value;
        if (cache.Count >= 512)
            cache.Clear();
        cache[value] = str;
        return str;
    }

    private static string GetMemTypeName(in Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return "NULL";
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return "integer";
        if ((m.Flags & MemFlags.Real) != 0) return "real";
        if ((m.Flags & MemFlags.Str) != 0) return "text";
        if ((m.Flags & MemFlags.Blob) != 0) return "blob";
        return "unknown";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long IntVal(in Mem m)
    {
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return (long)m.R;
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            if (System.Buffers.Text.Utf8Parser.TryParse(m.Z.AsSpan(0, m.N), out long v, out _))
                return v;
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LikePrefixMatch(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> text, bool caseSensitive)
    {
        if (prefix.Length > text.Length)
            return false;

        for (int i = 0; i < prefix.Length; i++)
        {
            byte p = prefix[i];
            byte t = text[i];
            if (!caseSensitive)
            {
                if (t >= 0x80)
                    return false;
                if (p >= (byte)'A' && p <= (byte)'Z') p = (byte)(p + 32);
                if (t >= (byte)'A' && t <= (byte)'Z') t = (byte)(t + 32);
            }

            if (p != t)
                return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(in Mem src, ref Mem dst)
    {
        dst.Release();
        dst.I = src.I;
        dst.R = src.R;
        dst.NZero = src.NZero;
        dst.Enc = src.Enc;
        dst.ESubtype = src.ESubtype;
        dst.Z = src.Z;
        dst.N = src.N;
        var f = src.Flags & ~MemFlags.Dyn;
        if ((f & (MemFlags.Str | MemFlags.Blob)) != 0
            && (f & (MemFlags.Static | MemFlags.Ephem)) == 0)
            f |= MemFlags.Ephem;
        dst.Flags = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShallowCopy(in Mem src, ref Mem dst)
    {
        dst.Release();
        dst.I = src.I;
        dst.R = src.R;
        dst.NZero = src.NZero;
        dst.Z = src.Z;
        dst.N = src.N;
        dst.Enc = src.Enc;
        dst.ESubtype = src.ESubtype;
        var f = src.Flags & ~MemFlags.Dyn;
        if ((f & (MemFlags.Str | MemFlags.Blob)) != 0
            && (f & (MemFlags.Static | MemFlags.Ephem)) == 0)
            f |= MemFlags.Ephem;
        dst.Flags = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopySingleResult(in Mem src, ref Mem dst)
    {
        var flags = src.Flags;
        const MemFlags complexFlags = MemFlags.Str | MemFlags.Blob | MemFlags.Dyn | MemFlags.Agg;
        if (((flags | dst.Flags) & complexFlags) == 0 &&
            src.RowSet == null &&
            src.BloomFilter == null &&
            dst.RowSet == null &&
            dst.BloomFilter == null)
        {
            dst.I = src.I;
            dst.R = src.R;
            dst.N = src.N;
            dst.NZero = src.NZero;
            dst.Z = null;
            dst.Obj = null;
            dst.XDel = null;
            dst.RowSet = null;
            dst.BloomFilter = null;
            dst.Flags = flags;
            dst.Enc = src.Enc;
            dst.ESubtype = src.ESubtype;
            return;
        }

        ShallowCopy(in src, ref dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ArithOp(in Mem a, in Mem b, ref Mem res, char op)
    {
        if ((a.Flags & MemFlags.Null) != 0 || (b.Flags & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        bool aInt = (a.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool bInt = (b.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (aInt && bInt && op != '/')
        {
            long ia = a.I, ib = b.I;
            long r = op switch
            {
                '+' => ia + ib,
                '-' => ia - ib,
                '*' => ia * ib,
                '%' => ib == 0 ? 0 : ia % ib,
                _ => 0
            };
            res.SetInt64(r);
        }
        else if (aInt && bInt && op == '/')
        {
            if (b.I == 0)
            {
                res.SetNull();
                return;
            }

            res.SetInt64(a.I / b.I);
        }
        else
        {
            double da = aInt ? (double)a.I : a.R;
            double db = bInt ? (double)b.I : b.R;
            double dr = op switch
            {
                '+' => da + db,
                '-' => da - db,
                '*' => da * db,
                '/' => db == 0 ? 0.0 : da / db,
                '%' => db == 0 ? 0.0 : da % db,
                _ => 0
            };
            res.SetDouble(dr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DivideOp(in Mem a, in Mem b, ref Mem res)
    {
        if ((a.Flags & MemFlags.Null) != 0 || (b.Flags & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        bool aInt = (a.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool bInt = (b.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (aInt && bInt)
        {
            if (b.I == 0)
            {
                res.SetNull();
                return;
            }

            res.SetInt64(a.I / b.I);
            return;
        }

        double da = aInt ? (double)a.I : a.R;
        double db = bInt ? (double)b.I : b.R;
        res.SetDouble(db == 0 ? 0.0 : da / db);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ConcatOp(Mem a, Mem b, ref Mem res)
    {
        if ((a.Flags & MemFlags.Null) != 0 || (b.Flags & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        bool releaseA = (a.Flags & (MemFlags.Str | MemFlags.Blob)) == 0;
        bool releaseB = (b.Flags & (MemFlags.Str | MemFlags.Blob)) == 0;
        byte[]? aliasScratch = null;
        try
        {
            VdbeMem.Stringify(ref a);
            VdbeMem.Stringify(ref b);
            int lena = a.N, lenb = b.N;
            int total = checked(lena + lenb);

            bool aliasesInput = res.Z != null &&
                (ReferenceEquals(res.Z, a.Z) || ReferenceEquals(res.Z, b.Z));
            Span<byte> destination = aliasesInput
                ? (aliasScratch = ArrayPool<byte>.Shared.Rent(total)).AsSpan(0, total)
                : res.PrepareBlobWrite(total);
            if (a.Z != null && lena > 0)
                a.Z.AsSpan(0, lena).CopyTo(destination);
            if (b.Z != null && lenb > 0)
                b.Z.AsSpan(0, lenb).CopyTo(destination[lena..]);

            if (aliasScratch != null)
                res.SetStringSpan(destination);
            else
            {
                res.N = total;
                res.Flags = MemFlags.Str | MemFlags.Term |
                    (res.Flags & MemFlags.Dyn);
                res.Enc = TextEncoding.Utf8;
            }
        }
        finally
        {
            if (aliasScratch != null)
                ArrayPool<byte>.Shared.Return(aliasScratch);
            if (releaseA) a.Release();
            if (releaseB) b.Release();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LogicOp(in Mem a, in Mem b, ref Mem res, bool isOr)
    {
        bool aNul = (a.Flags & MemFlags.Null) != 0;
        bool bNul = (b.Flags & MemFlags.Null) != 0;
        long ia = aNul ? 0 : IntVal(a);
        long ib = bNul ? 0 : IntVal(b);
        if (isOr)
        {
            if (ia != 0 || ib != 0) res.SetInt64(1);
            else if (aNul || bNul) res.SetNull();
            else res.SetInt64(0);
        }
        else
        {
            if (ia == 0 || ib == 0) res.SetInt64(0);
            else if (aNul || bNul) res.SetNull();
            else res.SetInt64(1);
        }
    }

    private string MemToString(in Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return "\x00N";
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return CacheIntMemString(m.I);
        if ((m.Flags & MemFlags.Real) != 0)
        {
            Span<char> buf = stackalloc char[33];
            buf[0] = 'R';
            m.R.TryFormat(buf[1..], out int written, "G17", System.Globalization.CultureInfo.InvariantCulture);
            return new string(buf[0..(written + 1)]);
        }
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
        {
            int n = m.N;
            return string.Create(n * 2 + 1, (z: m.Z, n), static (span, s) =>
            {
                span[0] = 'B';
                var bytes = s.z.AsSpan(0, s.n);
                for (int i = 0; i < bytes.Length; i++)
                {
                    int b = bytes[i];
                    span[i * 2 + 1] = b < 160 ? (char)('0' + (b >> 4)) : (char)('A' + (b >> 4) - 10);
                    span[i * 2 + 2] = (b & 0xF) < 10 ? (char)('0' + (b & 0xF)) : (char)('A' + (b & 0xF) - 10);
                }
            });
        }
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return CacheTextMemString(Utf8Cache.GetOrCreate(m.Z, 0, m.N));
        return "\x00N";
    }

    private void AppendMemToSb(in Mem m, StringBuilder sb)
    {
        if ((m.Flags & MemFlags.Null) != 0) { sb.Append("\x00N"); return; }
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) { sb.Append('I'); sb.Append(m.I); return; }
        if ((m.Flags & MemFlags.Real) != 0)
        {
            sb.Append('R');
            Span<char> buf = stackalloc char[32];
            m.R.TryFormat(buf, out int written, "G17", System.Globalization.CultureInfo.InvariantCulture);
            sb.Append(buf[..written]);
            return;
        }
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
        {
            sb.Append('B');
            var bytes = m.Z.AsSpan(0, m.N);
            for (int i = 0; i < bytes.Length; i++)
            {
                int b = bytes[i];
                sb.Append(b < 160 ? (char)('0' + (b >> 4)) : (char)('A' + (b >> 4) - 10));
                sb.Append((b & 0xF) < 10 ? (char)('0' + (b & 0xF)) : (char)('A' + (b & 0xF) - 10));
            }
            return;
        }
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null) { sb.Append('S'); sb.Append(Utf8Cache.GetOrCreate(m.Z, 0, m.N)); return; }
        sb.Append("\x00N");
    }

    [ThreadStatic]
    private static StringBuilder? _rowHashBuilder;

    [ThreadStatic]
    private static StringBuilder? _fkQueryBuilder;

    private string MakeRowHash(Mem[] row)
    {
        if (row.Length == 0) return string.Empty;
        if (row.Length == 1) return MemToString(row[0]);

        var sb = _rowHashBuilder ??= new StringBuilder(256);
        sb.Clear();
        for (int i = 0; i < row.Length; i++)
        {
            if (i > 0) sb.Append('\x01');
            AppendMemToSb(row[i], sb);
        }

        return sb.ToString();
    }

    private static RowFingerprint MakeRowFingerprint(ReadOnlySpan<Mem> row)
    {
        unchecked
        {
            ulong h1 = 1469598103934665603UL;
            ulong h2 = 1099511628211UL;

            for (int i = 0; i < row.Length; i++)
                AddMemToRowFingerprint(ref h1, ref h2, in row[i], i);

            return new RowFingerprint(h1, h2, row.Length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddMemToRowFingerprint(
        ref ulong h1, ref ulong h2, in Mem value, int index)
    {
        unchecked
        {
            h1 ^= (ulong)HashMem(in value,
                (long)(0x9E3779B185EBCA87UL + (uint)index));
            h1 *= 1099511628211UL;

            h2 ^= (ulong)HashMem(in value,
                (long)(0xC2B2AE3D27D4EB4FUL + (uint)(index * 1315423911)));
            h2 = (h2 << 13) | (h2 >> 51);
            h2 *= 0x9E3779B185EBCA87UL;
        }
    }

    private static Mem MakeStrMem(string s)
    {
        var bytes = s_utf8Cache.GetOrAdd(s, static k => Encoding.UTF8.GetBytes(k));
        return new Mem { Flags = MemFlags.Str | MemFlags.Static, Z = bytes, N = bytes.Length };
    }

    private static long HashMem(in Mem m, long seed)
    {
        unchecked
        {
            var h = seed ^ (long)0x9e3779b97f4a7c15;
            if ((m.Flags & MemFlags.Int) != 0)
            {
                h ^= m.I * 2654435769L;
            }
            else if ((m.Flags & MemFlags.Real) != 0)
            {
                h ^= BitConverter.DoubleToInt64Bits(m.R) * 2654435769L;
            }
            else if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            {
                for (int i = 0; i < m.N; i++) h = h * 31 + m.Z[i];
            }
            else if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            {
                for (int i = 0; i < m.N; i++) h = h * 31 + m.Z[i];
            }

            return h;
        }
    }
}
