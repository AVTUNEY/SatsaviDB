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
        for (int argIndex = 0; argIndex < ctx.ArgCount; argIndex++)
        {
            Mem m = args[argIndex];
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
            ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? args[0].I != 0 : Dbl(args[0]) != 0.0);
        ShallowCopyMem(cond ? args[1] : args[2], ref ctx.Result);
    }

    private static void ScalarMax(SatsaviContext ctx, Mem[] args) => ScalarExtreme(ctx, args, pickGreater: true);

    private static void ScalarMin(SatsaviContext ctx, Mem[] args) => ScalarExtreme(ctx, args, pickGreater: false);

    private static void ScalarExtreme(SatsaviContext ctx, Mem[] args, bool pickGreater)
    {
        int count = ctx.ArgCount;
        if (count == 0) { ctx.SetNull(); return; }
        int best = 0;
        for (int i = 0; i < count; i++)
        {
            if (IsNull(args[i])) { ctx.SetNull(); return; }
            int cmp = MemCompare(args[i], args[best]);
            if (pickGreater ? cmp > 0 : cmp <= 0)
                best = i;
        }
        ShallowCopyMem(args[best], ref ctx.Result);
    }

    private static void Soundex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string raw = Str(args[0]) ?? "";
        if (raw.Length == 0) { ctx.SetText("?000"); return; }
        const string codes = "0120600122455012623010202";
        char first = char.ToUpperInvariant(raw[0]);
        if (first < 'A' || first > 'Z') { ctx.SetText("?000"); return; }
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
        for (int argIndex = 0; argIndex < ctx.ArgCount; argIndex++)
        {
            Mem m = args[argIndex];
            if (!IsNull(m)) sb.Append(Str(m) ?? "");
        }
        ctx.SetText(sb.ToString());
    }

    private static void ConcatWs(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 1 || IsNull(args[0])) { ctx.SetNull(); return; }
        string sep = Str(args[0]) ?? "";
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        bool first = true;
        for (int i = 1; i < ctx.ArgCount; i++)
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
        if (ctx.ArgCount == 0 || IsNull(args[0])) { ctx.SetNull(); return; }
        ReadOnlySpan<byte> format = TextOrBlobBytes(args[0]);
        int nul = format.IndexOf((byte)0);
        if (nul >= 0) format = format.Slice(0, nul);
        byte[]? text = SqlPrintf.Format(format, args, 1, ctx.ArgCount);
        if (text == null) ctx.SetNull();
        else ctx.SetText(Encoding.UTF8.GetString(text));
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
        => ctx.SetInt64((args[0].Flags & MemFlags.Subtype) != 0 ? args[0].ESubtype : 0);

    private static void SqliteOffset(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();

    private static void UnistrQuote(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) { ctx.SetText("NULL"); return; }
        if ((args[0].Flags & MemFlags.Str) == 0) { Quote(ctx, args); return; }
        string s = StrVal(args[0]) ?? "";
        bool hasControl = false;
        foreach (char c in s)
            hasControl |= c < 0x20;
        var sb = _utilitySb ??= new StringBuilder(256);
        sb.Clear();
        sb.Append(hasControl ? "unistr('" : "'");
        foreach (char c in s)
        {
            if (c == '\'') sb.Append("''");
            else if (hasControl && c == '\\') sb.Append("\\\\");
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        sb.Append(hasControl ? "')" : "'");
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
        if (ctx.ArgCount == 0 || IsNull(args[0])) { ctx.SetNull(); return; }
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
