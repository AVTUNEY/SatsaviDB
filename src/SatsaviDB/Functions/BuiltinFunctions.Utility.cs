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
    [ThreadStatic] private static StringBuilder? _utilitySb;

    private static void TypeOf(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) ctx.SetText("null");
        else if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) ctx.SetText("integer");
        else if ((args[0].Flags & MemFlags.Real) != 0) ctx.SetText("real");
        else if ((args[0].Flags & MemFlags.Str) != 0) ctx.SetText("text");
        else if ((args[0].Flags & MemFlags.Blob) != 0) ctx.SetText("blob");
        else ctx.SetText("null");
    }

    private static void Coalesce(SatsaviContext ctx, Mem[] args)
    {
        foreach (var m in args)
        {
            if (!IsNull(m)) { ShallowCopyMem(m, ref ctx.Result); return; }
        }
        ctx.SetNull();
    }

    private static void IfNull(SatsaviContext ctx, Mem[] args)
    {
        ShallowCopyMem(!IsNull(args[0]) ? args[0] : args[1], ref ctx.Result);
    }

    private static void NullIf(SatsaviContext ctx, Mem[] args)
    {
        if (MemCompare(args[0], args[1]) == 0) ctx.SetNull();
        else ShallowCopyMem(args[0], ref ctx.Result);
    }

    private static void Iif(SatsaviContext ctx, Mem[] args)
    {
        bool cond = !IsNull(args[0]) &&
            ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? args[0].I != 0 :
             (args[0].Flags & MemFlags.Real) != 0 ? args[0].R != 0.0 : (Str(args[0]) != "0"));
        ShallowCopyMem(cond ? args[1] : args[2], ref ctx.Result);
    }

    private static void ScalarMax(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0) { ctx.SetNull(); return; }
        Mem best = args[0];
        for (int i = 1; i < args.Length; i++)
            if (!IsNull(args[i]) && (IsNull(best) || MemCompare(args[i], best) > 0))
                best = args[i];
        ShallowCopyMem(best, ref ctx.Result);
    }

    private static void ScalarMin(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0) { ctx.SetNull(); return; }
        Mem best = args[0];
        for (int i = 1; i < args.Length; i++)
            if (!IsNull(args[i]) && (IsNull(best) || MemCompare(args[i], best) < 0))
                best = args[i];
        ShallowCopyMem(best, ref ctx.Result);
    }

    private static void Soundex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string raw = Str(args[0]) ?? "";
        if (raw.Length == 0) { ctx.SetText("?000"); return; }
        const string codes = "0120600122455012623010202";
        char first = char.ToUpperInvariant(raw[0]);
        if (first < 'A' || first > 'Z') { ctx.SetText("?000"); return; }
        // Result is always exactly 4 chars — use stackalloc, no StringBuilder needed.
        Span<char> buf = stackalloc char[4];
        buf[0] = first;
        int len = 1;
        char last = codes[first - 'A'];
        for (int idx = 1; idx < raw.Length; idx++)
        {
            char c = char.ToUpperInvariant(raw[idx]);
            if (c < 'A' || c > 'Z') continue;
            char code = codes[c - 'A'];
            if (code != '0' && code != last) { buf[len++] = code; if (len == 4) break; }
            last = code;
        }
        while (len < 4) buf[len++] = '0';
        ctx.SetText(new string(buf));
    }

    private static void Concat(SatsaviContext ctx, Mem[] args)
    {
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        foreach (var m in args)
            if (!IsNull(m)) sb.Append(Str(m) ?? "");
        ctx.SetText(sb.ToString());
    }

    private static void ConcatWs(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 1 || IsNull(args[0])) { ctx.SetNull(); return; }
        string sep = Str(args[0]) ?? "";
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        bool first = true;
        for (int i = 1; i < args.Length; i++)
        {
            if (IsNull(args[i])) continue;
            if (!first) sb.Append(sep);
            sb.Append(Str(args[i]) ?? "");
            first = false;
        }
        ctx.SetText(sb.ToString());
    }

    private static void Format(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0 || IsNull(args[0])) { ctx.SetNull(); return; }
        string fmt = Str(args[0]) ?? "";
        try
        {
            ctx.SetText(SatsaviPrintf(fmt, args, 1));
        }
        catch (FormatException) { ctx.SetNull(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFormatChar(char c) => c is '+' or '-' or '.' or ' ' or (>= '0' and <= '9');

    private static string SatsaviPrintf(string fmt, Mem[] args, int firstArg)
    {
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        Span<char> fmtSpec = stackalloc char[4];   // "F" + up to 3 precision digits
        Span<char> dblBuf  = stackalloc char[64];  // formatted double output
        int ai = firstArg;
        for (int i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%') { sb.Append(fmt[i]); continue; }
            i++;
            if (i >= fmt.Length) break;

            int specStart = i;
            while (i < fmt.Length && IsFormatChar(fmt[i])) i++;
            if (i >= fmt.Length) break;
            char conv = fmt[i];
            if (ai >= args.Length && conv != '%') { sb.Append('?'); continue; }
            Mem a = ai < args.Length ? args[ai] : default!;
            switch (conv)
            {
                case '%': sb.Append('%'); break;
                case 'd': case 'i': ai++; sb.Append(Int64(a)); break;
                case 'f':
                    ai++;
                    int prec = 6;
                    int dotIdx = fmt.IndexOf('.', specStart, i - specStart);
                    if (dotIdx >= 0 && int.TryParse(fmt.AsSpan(dotIdx + 1, i - dotIdx - 1), out int p2)) prec = p2;
                    fmtSpec[0] = 'F';
                    prec.TryFormat(fmtSpec[1..], out int specLen, null, CultureInfo.InvariantCulture);
                    Dbl(a).TryFormat(dblBuf, out int dblLen, fmtSpec[..(1 + specLen)], CultureInfo.InvariantCulture);
                    sb.Append(dblBuf[..dblLen]);
                    break;
                case 'g':
                case 'e':
                    ai++;
                    Dbl(a).TryFormat(dblBuf, out int gLen, "G", CultureInfo.InvariantCulture);
                    sb.Append(dblBuf[..gLen]);
                    break;
                case 's': ai++; sb.Append(Str(a) ?? ""); break;
                case 'q':
                    ai++;
                    string sq = Str(a) ?? "";
                    sb.Append('\'');
                    foreach (char qc in sq) { if (qc == '\'') sb.Append("''"); else sb.Append(qc); }
                    sb.Append('\'');
                    break;
                case 'Q':
                    ai++;
                    if (IsNull(a)) sb.Append("NULL");
                    else
                    {
                        string sq2 = Str(a) ?? "";
                        sb.Append('\'');
                        foreach (char qc in sq2) { if (qc == '\'') sb.Append("''"); else sb.Append(qc); }
                        sb.Append('\'');
                    }
                    break;
                default: sb.Append('%'); sb.Append(conv); break;
            }
        }
        return sb.ToString();
    }

    private static void Unistr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var s = Str(args[0]) ?? "";
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char next = s[i + 1];
                if (next == '\\') { sb.Append('\\'); i += 2; continue; }
                if (next == 'u' && i + 5 < s.Length + 1 && TryParseHex4(s, i + 2, out int cp4))
                { sb.Append(char.ConvertFromUtf32(cp4)); i += 6; continue; }
                if (next == 'U' && i + 9 < s.Length + 1 && TryParseHex8(s, i + 2, out int cp8))
                { sb.Append(char.ConvertFromUtf32(cp8)); i += 10; continue; }
                if (next == '+' && i + 6 < s.Length + 1 && TryParseHex4(s, i + 2, out int cpPlus))
                { sb.Append(char.ConvertFromUtf32(cpPlus)); i += 6; continue; }
            }
            sb.Append(s[i++]);
        }
        ctx.SetText(sb.ToString());
    }

    private static bool TryParseHex4(string s, int pos, out int cp)
    {
        cp = 0;
        if (pos + 4 > s.Length) return false;
        return int.TryParse(s.AsSpan(pos, 4), System.Globalization.NumberStyles.HexNumber, null, out cp);
    }

    private static bool TryParseHex8(string s, int pos, out int cp)
    {
        cp = 0;
        if (pos + 8 > s.Length) return false;
        return int.TryParse(s.AsSpan(pos, 8), System.Globalization.NumberStyles.HexNumber, null, out cp)
               && cp <= 0x10FFFF;
    }

    private static void Subtype(SatsaviContext ctx, Mem[] args)
        => ctx.SetInt64(0);

    private static void SqliteOffset(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();

    private static void UnistrQuote(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) { ctx.SetText("NULL"); return; }
        string? s = StrVal(args[0]);
        if (s == null) { ctx.SetNull(); return; }
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        sb.Append('\'');
        foreach (var c in s)
        {
            if (c == '\'') { sb.Append("''"); }
            else if (c < 0x80) { sb.Append(c); }
            else if (c <= 0xFFFF)
            {
                int v = (int)c;
                sb.Append('\\'); sb.Append('u');
                sb.Append(HexDigit((v >> 12) & 0xF));
                sb.Append(HexDigit((v >> 8) & 0xF));
                sb.Append(HexDigit((v >> 4) & 0xF));
                sb.Append(HexDigit(v & 0xF));
            }
            else
            {
                int v = (int)c;
                sb.Append('\\'); sb.Append('U');
                sb.Append(HexDigit((v >> 28) & 0xF));
                sb.Append(HexDigit((v >> 24) & 0xF));
                sb.Append(HexDigit((v >> 20) & 0xF));
                sb.Append(HexDigit((v >> 16) & 0xF));
                sb.Append(HexDigit((v >> 12) & 0xF));
                sb.Append(HexDigit((v >> 8) & 0xF));
                sb.Append(HexDigit((v >> 4) & 0xF));
                sb.Append(HexDigit(v & 0xF));
            }
        }
        sb.Append('\'');
        ctx.SetText(sb.ToString());
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static char HexDigit(int v) => (char)(v < 10 ? '0' + v : 'A' + v - 10);

    private static void FnRandom(SatsaviContext ctx, Mem[] args)
    {
        Span<byte> buf = stackalloc byte[8];
        _rng.NextBytes(buf);
        ctx.SetInt64(System.BitConverter.ToInt64(buf));
    }

    private static void FnChanges(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.Db is SatsaviConnection c) ctx.SetInt64(c.Changes);
        else ctx.SetInt64(0);
    }

    private static void FnTotalChanges(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.Db is SatsaviConnection c) ctx.SetInt64(c.TotalChanges);
        else ctx.SetInt64(0);
    }

    private static void FnLastInsertRowid(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.Db is SatsaviConnection c) ctx.SetInt64(c.LastInsertRowid);
        else ctx.SetInt64(0);
    }

    private static void FnSatsaviVersion(SatsaviContext ctx, Mem[] args)
        => ctx.SetText("3.46.0");

    private static void FnSatsaviSourceId(SatsaviContext ctx, Mem[] args)
        => ctx.SetText("SatsaviDB 1.0 (C# reimplementation)");

    private static void FnCompileOptionUsed(SatsaviContext ctx, Mem[] args)
        => ctx.SetInt64(0);

    private static void FnCompileOptionGet(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();

    private static void FnSqliteLog(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();

    private static void Likelihood(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0 || IsNull(args[0])) { ctx.SetNull(); return; }
        var m = args[0];
        if ((m.Flags & MemFlags.Int) != 0) ctx.SetInt64(m.I);
        else if ((m.Flags & MemFlags.Real) != 0) ctx.SetDouble(m.R);
        else if ((m.Flags & MemFlags.Blob) != 0) ctx.SetBlob(m.Z ?? Array.Empty<byte>());
        else ctx.SetText(Str(m) ?? "");
    }

    private static void Base64Func(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        byte[] bytes = (args[0].Flags & MemFlags.Blob) != 0
            ? args[0].Z ?? Array.Empty<byte>()
            : Encoding.UTF8.GetBytes(Str(args[0]) ?? "");
        ctx.SetText(Convert.ToBase64String(bytes));
    }

    private static void Unbase64Func(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        try { ctx.SetBlob(Convert.FromBase64String(Str(args[0]) ?? "")); }
        catch (FormatException) { ctx.SetNull(); }
    }
}
