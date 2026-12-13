using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Infrastructure.Codecs;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;
using SatsaviDB.Compiler;

namespace SatsaviDB.Functions;

internal static partial class BuiltinFunctions
{
    private static void Length(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var a = args[0];
        if ((a.Flags & MemFlags.Blob) != 0) { ctx.SetInt64(a.N); return; }

        if ((a.Flags & MemFlags.Str) != 0 && a.Z != null)
        {
            ReadOnlySpan<byte> text = a.Z.AsSpan(0, a.N);
            int end = text.IndexOf((byte)0);
            ctx.SetInt64(CountUtf8CodePoints(end < 0 ? text : text[..end]));
            return;
        }
        string s = Str(a) ?? "";
        ctx.SetInt64(CountCodePoints(s));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    private static void OctetLength(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var a = args[0];

        if ((a.Flags & (MemFlags.Str | MemFlags.Blob)) != 0) { ctx.SetInt64(a.N); return; }
        string s = Str(a) ?? "";
        ctx.SetInt64(Encoding.UTF8.GetByteCount(s));
    }

    private static int CountCodePoints(string s)
    {
        int count = 0;
        for (int i = 0; i < s.Length;)
        {
            i += char.IsSurrogatePair(s, i) ? 2 : 1;
            count++;
        }
        return count;
    }

    private static void Upper(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if (TryAsciiUpperLower(ctx, args[0], toUpper: true))
            return;

        ctx.SetText((Str(args[0]) ?? "").ToUpperInvariant());
    }

    private static void Lower(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if (TryAsciiUpperLower(ctx, args[0], toUpper: false))
            return;

        ctx.SetText((Str(args[0]) ?? "").ToLowerInvariant());
    }

    private static bool TryAsciiUpperLower(SatsaviContext ctx, in Mem value, bool toUpper)
    {
        if ((value.Flags & MemFlags.Str) == 0 || value.Z == null)
            return false;

        ReadOnlySpan<byte> source = value.Z.AsSpan(0, value.N);
        bool changed = false;
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];

            if (toUpper)
                changed |= b >= (byte)'a' && b <= (byte)'z';
            else
                changed |= b >= (byte)'A' && b <= (byte)'Z';
        }

        if (!changed)
        {
            ctx.SetTextSpan(source);
            return true;
        }

        byte[]? rented = null;
        Span<byte> dest = source.Length <= 256
            ? stackalloc byte[source.Length]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(source.Length)).AsSpan(0, source.Length);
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

            ctx.SetTextSpan(dest);
        }
        finally
        {
            if (rented != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }

        return true;
    }

    private static void Trim(SatsaviContext ctx, Mem[] args) => TrimImpl(ctx, args, left: true, right: true);

    private static void LTrim(SatsaviContext ctx, Mem[] args) => TrimImpl(ctx, args, left: true, right: false);

    private static void RTrim(SatsaviContext ctx, Mem[] args) => TrimImpl(ctx, args, left: false, right: true);

    private static void TrimImpl(SatsaviContext ctx, Mem[] args, bool left, bool right)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        string chars = " ";
        if (ctx.ArgCount >= 2)
        {
            if (IsNull(args[1])) { ctx.SetNull(); return; }
            chars = Str(args[1]) ?? "";
        }
        ReadOnlySpan<char> trimmed = s.AsSpan();
        if (chars.Length > 0)
        {
            if (left) trimmed = trimmed.TrimStart(chars.AsSpan());
            if (right) trimmed = trimmed.TrimEnd(chars.AsSpan());
        }
        ctx.SetText(trimmed.Length == s.Length ? s : new string(trimmed));
    }

    private static void Substr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[1]) || (ctx.ArgCount == 3 && IsNull(args[2]))) { ctx.SetNull(); return; }
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        bool isBlob = (args[0].Flags & MemFlags.Blob) != 0;
        if (isBlob && args[0].N == 0) { ctx.SetNull(); return; }
        ReadOnlySpan<byte> z = TextOrBlobBytes(args[0]);
        if (!isBlob)
        {
            int nul = z.IndexOf((byte)0);
            if (nul >= 0) z = z.Slice(0, nul);
        }

        long p1 = Int64(args[1]);
        long len = isBlob || p1 >= 0 ? z.Length : Utf8CharCount(z);
        long p2 = ctx.ArgCount == 3 ? Int64(args[2]) : SatsaviLimits.MaxLength;
        SubstrRange(ref p1, ref p2, len);

        if (isBlob)
        {
            if (p1 >= z.Length)
            {
                p1 = 0;
                p2 = 0;
            }
            else if (p2 > z.Length - p1)
            {
                p2 = z.Length - p1;
            }
            ctx.SetBlobSpan(z.Slice((int)p1, (int)p2));
            return;
        }

        int start = Utf8Advance(z, 0, p1);
        int stop = Utf8Advance(z, start, p2);
        ctx.SetTextSpan(z.Slice(start, stop - start));
    }

    internal static void SubstrRange(ref long p1, ref long p2, long length)
    {
        bool negP2 = p2 < 0;
        if (negP2)
            p2 = p2 == long.MinValue ? long.MaxValue : -p2;

        if (p1 < 0)
        {
            p1 += length;
            if (p1 < 0)
            {
                p2 += p1;
                if (p2 < 0) p2 = 0;
                p1 = 0;
            }
        }
        else if (p1 > 0)
        {
            p1--;
        }
        else if (p2 > 0)
        {
            p2--;
        }

        if (negP2)
        {
            p1 -= p2;
            if (p1 < 0)
            {
                p2 += p1;
                p1 = 0;
            }
        }
    }

    private static ReadOnlySpan<byte> TextOrBlobBytes(in Mem m)
    {
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
            return m.Z == null ? ReadOnlySpan<byte>.Empty : m.Z.AsSpan(0, m.N);
        return Encoding.UTF8.GetBytes(Str(m) ?? "");
    }

    private static int Utf8Advance(ReadOnlySpan<byte> z, int at, long characters)
    {
        while (at < z.Length && characters > 0)
        {
            at++;
            while (at < z.Length && (z[at] & 0xC0) == 0x80) at++;
            characters--;
        }
        return at;
    }

    private static long Utf8CharCount(ReadOnlySpan<byte> z)
    {
        long count = 0;
        foreach (byte b in z)
        {
            if ((b & 0xC0) != 0x80) count++;
        }
        return count;
    }

    private static void Replace(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string from = Str(args[1]) ?? "";
        if (from.Length == 0)
        {
            ctx.SetTextSpan(TextOrBlobBytes(args[0]));
            return;
        }
        if (IsNull(args[2])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        string to = Str(args[2]) ?? "";
        ctx.SetText(s.Replace(from, to, StringComparison.Ordinal));
    }

    private static void Instr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string haystack = Str(args[0]) ?? "";
        string needle = Str(args[1]) ?? "";
        if (needle.Length == 0) { ctx.SetInt64(1); return; }
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        ctx.SetInt64(idx < 0 ? 0 : idx + 1);
    }

    private static void Hex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetText(""); return; }
        ctx.SetText(Convert.ToHexString(TextOrBlobBytes(args[0])));
    }

    private static void Unhex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || (ctx.ArgCount >= 2 && IsNull(args[1]))) { ctx.SetNull(); return; }
        string hex = TextBeforeNul(Str(args[0]) ?? "");
        string pass = ctx.ArgCount >= 2 ? TextBeforeNul(Str(args[1]) ?? "") : "";
        var bytes = new List<byte>(hex.Length / 2);
        int i = 0;
        while (i < hex.Length)
        {
            if (!Uri.IsHexDigit(hex[i]))
            {
                int width = char.IsSurrogatePair(hex, i) ? 2 : 1;
                if (pass.IndexOf(hex.Substring(i, width), StringComparison.Ordinal) < 0) { ctx.SetNull(); return; }
                i += width;
                continue;
            }
            if (i + 1 >= hex.Length || !Uri.IsHexDigit(hex[i + 1])) { ctx.SetNull(); return; }
            bytes.Add((byte)((Uri.FromHex(hex[i]) << 4) | Uri.FromHex(hex[i + 1])));
            i += 2;
        }
        ctx.SetBlob(bytes.ToArray());
    }

    private static string TextBeforeNul(string text)
    {
        int nul = text.IndexOf('\0');
        return nul < 0 ? text : text[..nul];
    }

    private static void Char(SatsaviContext ctx, Mem[] args)
    {
        var bytes = new byte[ctx.ArgCount * 4];
        int n = 0;
        for (int argIndex = 0; argIndex < ctx.ArgCount; argIndex++)
        {
            long x = Int64(args[argIndex]);
            uint c = x < 0 || x > 0x10FFFF ? 0xFFFDu : (uint)x;
            if (c < 0x80)
            {
                bytes[n++] = (byte)c;
            }
            else if (c < 0x800)
            {
                bytes[n++] = (byte)(0xC0 | (c >> 6));
                bytes[n++] = (byte)(0x80 | (c & 0x3F));
            }
            else if (c < 0x10000)
            {
                bytes[n++] = (byte)(0xE0 | (c >> 12));
                bytes[n++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                bytes[n++] = (byte)(0x80 | (c & 0x3F));
            }
            else
            {
                bytes[n++] = (byte)(0xF0 | (c >> 18));
                bytes[n++] = (byte)(0x80 | ((c >> 12) & 0x3F));
                bytes[n++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                bytes[n++] = (byte)(0x80 | (c & 0x3F));
            }
        }
        ctx.SetTextSpan(bytes.AsSpan(0, n));
    }

    private static void Unicode(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ReadOnlySpan<byte> z = TextOrBlobBytes(args[0]);
        if (z.Length == 0 || z[0] == 0) { ctx.SetNull(); return; }
        int off = 0;
        ctx.SetInt64(Utf8Codec.ReadUtf8CodePoint(z, ref off));
    }

    private static void Quote(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetText("NULL"); return; }
        if ((args[0].Flags & MemFlags.Blob) != 0 && args[0].Z != null)
        {
            ctx.SetText(string.Concat("X'", Convert.ToHexString(args[0].Z.AsSpan(0, args[0].N)), "'"));
            return;
        }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            ctx.SetText(args[0].I.ToString(CultureInfo.InvariantCulture)); return;
        }
        if ((args[0].Flags & MemFlags.Real) != 0)
        {
            ctx.SetText(QuoteReal(args[0].R)); return;
        }
        string s = Str(args[0]) ?? "";
        int end = s.IndexOf('\0', StringComparison.Ordinal);
        if (end >= 0)
            s = s[..end];
        ctx.SetText(string.Concat("'", s.Replace("'", "''", StringComparison.Ordinal), "'"));
    }

    private static string QuoteReal(double r)
    {
        string text = SqlPrintf.FormatReal("%!0.15g", r);
        if (SqlNumericText.PrefixDouble(Encoding.ASCII.GetBytes(text)) == r)
            return text;
        return SqlPrintf.FormatReal("%!0.20e", r);
    }

    private static void LPad(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var len = (int)Int64(args[1]);
        string pad = ctx.ArgCount > 2 ? (Str(args[2]) ?? " ") : " ";
        if (pad.Length == 0) pad = " ";
        if (s.Length >= len) { ctx.SetText(s[..len]); return; }
        int needed = len - s.Length;
        ctx.SetText(string.Create(len, (pad, s, needed), static (span, state) =>
        {
            for (int i = 0; i < state.needed; i++)
                span[i] = state.pad[i % state.pad.Length];
            state.s.AsSpan().CopyTo(span[state.needed..]);
        }));
    }

    private static void RPad(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var len = (int)Int64(args[1]);
        string pad = ctx.ArgCount > 2 ? (Str(args[2]) ?? " ") : " ";
        if (pad.Length == 0) pad = " ";
        if (s.Length >= len) { ctx.SetText(s[..len]); return; }
        ctx.SetText(string.Create(len, (pad, s), static (span, state) =>
        {
            state.s.AsSpan().CopyTo(span);
            for (int i = state.s.Length; i < span.Length; i++)
                span[i] = state.pad[(i - state.s.Length) % state.pad.Length];
        }));
    }

    private static void Repeat(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var n = (int)Int64(args[1]);
        if (n <= 0 || s.Length == 0) { ctx.SetText(""); return; }
        if (s.Length == 1) { ctx.SetText(new string(s[0], n)); return; }
        ctx.SetText(string.Create(s.Length * n, (s, n), static (span, state) =>
        {
            for (int i = 0; i < state.n; i++)
                state.s.AsSpan().CopyTo(span[(i * state.s.Length)..]);
        }));
    }

    private static void Reverse(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (s.Length == 0) { ctx.SetText(""); return; }
        bool ascii = true;
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 127) { ascii = false; break; }
        if (ascii)
        {
            ctx.SetText(string.Create(s.Length, s, static (span, src) =>
            {
                for (int i = 0; i < src.Length; i++) span[i] = src[src.Length - 1 - i];
            }));
            return;
        }
        int[] elementStarts = StringInfo.ParseCombiningCharacters(s);
        ctx.SetText(string.Create(s.Length, (s, elementStarts), static (destination, state) =>
        {
            int position = 0;
            for (int i = state.elementStarts.Length - 1; i >= 0; i--)
            {
                int start = state.elementStarts[i];
                int length = (i + 1 < state.elementStarts.Length
                    ? state.elementStarts[i + 1]
                    : state.s.Length) - start;
                state.s.AsSpan(start, length).CopyTo(destination[position..]);
                position += length;
            }
        }));
    }

    private static void Space(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var n = (int)Int64(args[0]);
        ctx.SetText(n > 0 ? new string(' ', n) : "");
    }

    private static void CharIndex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string needle = Str(args[0]) ?? "";
        string hay = Str(args[1]) ?? "";
        int start = ctx.ArgCount > 2 ? Math.Max(0, (int)Int64(args[2]) - 1) : 0;
        int idx = hay.IndexOf(needle, start, StringComparison.Ordinal);
        ctx.SetInt64(idx < 0 ? 0 : idx + 1);
    }

    private static void StartsWith(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        string pfx = Str(args[1]) ?? "";
        ctx.SetInt64(s.StartsWith(pfx, StringComparison.Ordinal) ? 1 : 0);
    }

    private static void EndsWith(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        string sfx = Str(args[1]) ?? "";
        ctx.SetInt64(s.EndsWith(sfx, StringComparison.Ordinal) ? 1 : 0);
    }
}
