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
            ctx.SetInt64(CountUtf8CodePoints(a.Z.AsSpan(0, a.N)));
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
            if (b >= 0x80)
                return false;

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

    private static void Trim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (ctx.ArgCount >= 2 && !IsNull(args[1]))
        {
            string chars = Str(args[1]) ?? "";
            var trimmed = s.AsSpan().Trim(chars.AsSpan());
            ctx.SetText(trimmed.Length == s.Length ? s : new string(trimmed));
        }
        else ctx.SetText(s.Trim());
    }

    private static void LTrim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (ctx.ArgCount >= 2 && !IsNull(args[1]))
        {
            var trimmed = s.AsSpan().TrimStart((Str(args[1]) ?? "").AsSpan());
            ctx.SetText(trimmed.Length == s.Length ? s : new string(trimmed));
        }
        else ctx.SetText(s.TrimStart());
    }

    private static void RTrim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (ctx.ArgCount >= 2 && !IsNull(args[1]))
        {
            var trimmed = s.AsSpan().TrimEnd((Str(args[1]) ?? "").AsSpan());
            ctx.SetText(trimmed.Length == s.Length ? s : new string(trimmed));
        }
        else ctx.SetText(s.TrimEnd());
    }

    private static void Substr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        long start = ctx.ArgCount >= 2 ? Int64(args[1]) : 1;
        long length = ctx.ArgCount >= 3 ? Int64(args[2]) : (long)s.Length;

        if (start < 1)
        {
            if (length > 0) length += start - 1;
            start = 1;
        }

        var idx = (int)(start - 1);
        if (idx >= s.Length || length <= 0) { ctx.SetText(""); return; }
        var len = (int)Math.Min(length, s.Length - idx);
        ctx.SetText(s.Substring(idx, len));
    }

    private static void Replace(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        string from = Str(args[1]) ?? "";
        string to = Str(args[2]) ?? "";
        if (from.Length == 0) { ctx.SetText(s); return; }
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
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var a = args[0];
        if ((a.Flags & (MemFlags.Blob | MemFlags.Str)) != 0 && a.Z != null)
        {
            ctx.SetText(Convert.ToHexString(a.Z.AsSpan(0, a.N)));
            return;
        }
        ctx.SetText(Convert.ToHexString(Encoding.UTF8.GetBytes(Str(a) ?? "")));
    }

    private static void Unhex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";

        try
        {

            if (ctx.ArgCount >= 2 && !IsNull(args[1]))
            {
                string pad = Str(args[1]) ?? "";
                s = s.Replace(pad, "", StringComparison.Ordinal);
            }

            if (s.Length % 2 != 0) s = "0" + s;
            byte[] bytes = Convert.FromHexString(s);
            ctx.SetBlob(bytes);
        }
        catch (FormatException) { ctx.SetNull(); }
    }

    private static void Char(SatsaviContext ctx, Mem[] args)
    {
        var sb = new StringBuilder(ctx.ArgCount);
        for (int argIndex = 0; argIndex < ctx.ArgCount; argIndex++)
        {
            Mem m = args[argIndex];
            var cp = (int)Int64(m);
            sb.Append(char.ConvertFromUtf32(Math.Clamp(cp, 0, 0x10FFFF)));
        }
        ctx.SetText(sb.ToString());
    }

    private static void Unicode(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var a = args[0];

        if ((a.Flags & MemFlags.Str) != 0 && a.Z != null && a.N > 0)
        {
            int off = 0;
            ctx.SetInt64(Utf8Codec.ReadUtf8CodePoint(a.Z.AsSpan(0, a.N), ref off));
            return;
        }
        string s = Str(a) ?? "";
        if (s.Length == 0) { ctx.SetNull(); return; }
        ctx.SetInt64(char.ConvertToUtf32(s, 0));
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
            ctx.SetText(args[0].R.ToString("G", CultureInfo.InvariantCulture)); return;
        }
        string s = Str(args[0]) ?? "";
        ctx.SetText(string.Concat("'", s.Replace("'", "''", StringComparison.Ordinal), "'"));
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
