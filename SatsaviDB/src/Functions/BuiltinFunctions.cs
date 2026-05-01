using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Common;
using SatsaviDB.Utils.Codecs;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
using SatsaviDB.Compiler;

namespace SatsaviDB.Functions;

internal static class BuiltinFunctions
{
    internal static void RegisterAll()
    {
        R("abs", 1, Abs);
        R("length", 1, Length);
        R("octet_length", 1, OctetLength);
        R("upper", 1, Upper);
        R("lower", 1, Lower);
        R("ltrim", -1, LTrim);
        R("rtrim", -1, RTrim);
        R("trim", -1, Trim);
        R("substr", -1, Substr);
        R("substring", -1, Substr);
        R("replace", 3, Replace);
        R("instr", 2, Instr);
        R("hex", 1, Hex);
        R("unhex", -1, Unhex);
        R("char", -1, Char);
        R("unicode", 1, Unicode);
        R("quote", 1, Quote);
        R("typeof", 1, TypeOf);
        R("coalesce", -1, Coalesce);
        R("ifnull", 2, IfNull);
        R("nullif", 2, NullIf);
        R("round", -1, Round);
        R("randomblob", 1, RandomBlob);
        R("zeroblob", 1, ZeroBlob);
        R("sign", 1, Sign);
        R("printf", -1, Format);
        R("format", -1, Format);
        R("glob", 2, GlobFunc);
        R("like", -1, LikeFunc);
        R("iif", 3, Iif);
        R("max", -1, ScalarMax);
        R("min", -1, ScalarMin);
        R("soundex", 1, Soundex);
        R("concat", -1, Concat);
        R("concat_ws", -1, ConcatWs);

        R("ceil", 1, MathCeil);
        R("ceiling", 1, MathCeil);
        R("floor", 1, MathFloor);
        R("trunc", 1, MathTrunc);
        R("sqrt", 1, MathSqrt);
        R("cbrt", 1, MathCbrt);
        R("pow", 2, MathPow);
        R("power", 2, MathPow);
        R("exp", 1, MathExp);
        R("ln", 1, MathLn);
        R("log", -1, MathLog);
        R("log2", 1, MathLog2);
        R("log10", 1, MathLog10);
        R("pi", 0, MathPi);
        R("sin", 1, MathSin);
        R("cos", 1, MathCos);
        R("tan", 1, MathTan);
        R("asin", 1, MathAsin);
        R("acos", 1, MathAcos);
        R("atan", 1, MathAtan);
        R("atan2", 2, MathAtan2);
        R("degrees", 1, MathDegrees);
        R("radians", 1, MathRadians);
        R("cot", 1, MathCot);
        R("mod", 2, MathMod);
        R("hypot", 2, MathHypot);
        R("sign", 1, Sign);

        R("sinh", 1, MathSinh);
        R("cosh", 1, MathCosh);
        R("tanh", 1, MathTanh);
        R("asinh", 1, MathAsinh);
        R("acosh", 1, MathAcosh);
        R("atanh", 1, MathAtanh);

        R("unistr", 1, Unistr);
        R("subtype", 1, Subtype);
        R("sqlite_offset", 1, SqliteOffset);
        R("if", 3, Iif);

        R("lpad", 3, LPad);
        R("rpad", 3, RPad);
        R("repeat", 2, Repeat);
        R("reverse", 1, Reverse);
        R("space", 1, Space);
        R("charindex", -1, CharIndex);
        R("startswith", 2, StartsWith);
        R("endswith", 2, EndsWith);
        R("remainder", 2, MathRemainder);
        R("parse_int", 1, FnParseInt);
        R("parse_real", 1, FnParseReal);

        R("random", 0, FnRandom);
        R("changes", 0, FnChanges);
        R("total_changes", 0, FnTotalChanges);
        R("last_insert_rowid", 0, FnLastInsertRowid);
        R("satsavi_version", 0, FnSatsaviVersion);
        R("satsavi_source_id", 0, FnSatsaviSourceId);
        R("sqlite_version", 0, FnSatsaviVersion);
        R("sqlite_source_id", 0, FnSatsaviSourceId);
        R("sqlite_log", 2, FnSqliteLog);

        R("satsavi_compileoption_used", 1, FnCompileOptionUsed);
        R("satsavi_compileoption_get", 1, FnCompileOptionGet);

        R("likelihood", 2, Likelihood);
        R("likely", 1, Likelihood);
        R("unlikely", 1, Likelihood);

        R("char_length", 1, Length);

        R("unistr_quote", 1, UnistrQuote);

        R("fts_match", 3, FtsMatch);
        R("highlight", 4, FtsHighlight);
        R("snippet", 6, FtsSnippet);
        R("bm25", -1, FtsBm25);
        R("fts5_tokenize", 1, Fts5Tokenize);
        R("base64", 1, Base64Func);
        R("unbase64", 1, Unbase64Func);
    }

    private static void R(string name, int nArg, SatsaviScalarFunc fn)
        => FunctionRegistry.Register(new FuncDef(name, nArg, fn));

    private static string? Str(Mem m)
    {
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & MemFlags.Int) != 0 || (m.Flags & MemFlags.IntReal) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return m.R.ToString("G", CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return null;
    }

    private static double Dbl(Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            if (System.Buffers.Text.Utf8Parser.TryParse(m.Z.AsSpan(0, m.N), out double v, out _))
                return v;
        }
        return 0.0;
    }

    private static long Int64(Mem m)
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

    private static bool IsNull(Mem m) => (m.Flags & MemFlags.Null) != 0;

    private static void Abs(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            long v = args[0].I;
            ctx.SetInt64(v < 0 ? (v == long.MinValue ? long.MaxValue : -v) : v);
        }
        else ctx.SetDouble(Math.Abs(Dbl(args[0])));
    }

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
        ctx.SetText((Str(args[0]) ?? "").ToUpperInvariant());
    }

    private static void Lower(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetText((Str(args[0]) ?? "").ToLowerInvariant());
    }

    private static void Trim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (args.Length >= 2 && !IsNull(args[1]))
        {
            string chars = Str(args[1]) ?? "";
            ctx.SetText(s.AsSpan().Trim(chars.AsSpan()).ToString());
        }
        else ctx.SetText(s.Trim());
    }

    private static void LTrim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (args.Length >= 2 && !IsNull(args[1]))
            ctx.SetText(s.AsSpan().TrimStart((Str(args[1]) ?? "").AsSpan()).ToString());
        else ctx.SetText(s.TrimStart());
    }

    private static void RTrim(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        if (args.Length >= 2 && !IsNull(args[1]))
            ctx.SetText(s.AsSpan().TrimEnd((Str(args[1]) ?? "").AsSpan()).ToString());
        else ctx.SetText(s.TrimEnd());
    }

    private static void Substr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        long start = args.Length >= 2 ? Int64(args[1]) : 1;
        long length = args.Length >= 3 ? Int64(args[2]) : (long)s.Length;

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

            if (args.Length >= 2 && !IsNull(args[1]))
            {
                string pad = Str(args[1]) ?? "";
                s = s.Replace(pad, "", StringComparison.Ordinal);
            }

            if (s.Length % 2 != 0) s = "0" + s;
            byte[] bytes = Convert.FromHexString(s);
            ctx.SetBlob(bytes);
        }
        catch { ctx.SetNull(); }
    }

    private static void Char(SatsaviContext ctx, Mem[] args)
    {
        var sb = new StringBuilder(args.Length);
        foreach (var m in args)
        {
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
            ctx.SetText("X'" + Convert.ToHexString(args[0].Z[..args[0].N]).ToUpperInvariant() + "'");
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
        ctx.SetText("'" + s.Replace("'", "''", StringComparison.Ordinal) + "'");
    }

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
            if (!IsNull(m)) { Copy(m, ref ctx.Result); return; }
        }
        ctx.SetNull();
    }

    private static void IfNull(SatsaviContext ctx, Mem[] args)
    {
        if (!IsNull(args[0])) Copy(args[0], ref ctx.Result);
        else Copy(args[1], ref ctx.Result);
    }

    private static void NullIf(SatsaviContext ctx, Mem[] args)
    {

        if (MemCompare(args[0], args[1]) == 0) ctx.SetNull();
        else Copy(args[0], ref ctx.Result);
    }

    private static void Round(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        int digits = args.Length >= 2 ? (int)Int64(args[1]) : 0;
        double v = Dbl(args[0]);
        ctx.SetDouble(Math.Round(v, Math.Clamp(digits, 0, 30), MidpointRounding.AwayFromZero));
    }

    private static readonly Random _rng = new();
    private static void RandomBlob(SatsaviContext ctx, Mem[] args)
    {
        var n = (int)Math.Max(0, Math.Min(Int64(args[0]), 1_000_000));
        var buf = new byte[n];
        _rng.NextBytes(buf);
        ctx.SetBlob(buf);
    }

    private static void ZeroBlob(SatsaviContext ctx, Mem[] args)
    {
        var n = (int)Math.Max(0, Math.Min(Int64(args[0]), 1_000_000));
        ctx.SetBlob(new byte[n]);
    }

    private static void Sign(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            ctx.SetInt64(args[0].I < 0 ? -1 : args[0].I > 0 ? 1 : 0);
        else
        {
            double v = Dbl(args[0]);
            ctx.SetDouble(double.IsNaN(v) ? double.NaN : v < 0 ? -1.0 : v > 0 ? 1.0 : 0.0);
        }
    }

    private static void Format(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0 || IsNull(args[0])) { ctx.SetNull(); return; }
        string fmt = Str(args[0]) ?? "";
        try
        {
            ctx.SetText(SatsaviPrintf(fmt, args, 1));
        }
        catch { ctx.SetNull(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFormatChar(char c) => c is '+' or '-' or '.' or ' ' or (>= '0' and <= '9');

    private static string SatsaviPrintf(string fmt, Mem[] args, int firstArg)
    {
        var sb = new StringBuilder(fmt.Length + 16);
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
                    sb.Append(Dbl(a).ToString("F" + prec, CultureInfo.InvariantCulture)); break;
                case 'g':
                case 'e':
                    ai++; sb.Append(Dbl(a).ToString("G", CultureInfo.InvariantCulture)); break;
                case 's': ai++; sb.Append(Str(a) ?? ""); break;
                case 'q':
                    ai++;
                    string sq = Str(a) ?? "";
                    sb.Append('\''); sb.Append(sq.Replace("'", "''")); sb.Append('\''); break;
                case 'Q':
                    ai++;
                    if (IsNull(a)) sb.Append("NULL");
                    else { string sq2 = Str(a) ?? ""; sb.Append('\''); sb.Append(sq2.Replace("'", "''")); sb.Append('\''); }
                    break;
                default: sb.Append('%'); sb.Append(conv); break;
            }
        }
        return sb.ToString();
    }

    private static void GlobFunc(SatsaviContext ctx, Mem[] args)
    {
        var pa = args[0];
        var sa = args[1];
        
        string pattern = Str(pa) ?? "";
        string str = Str(sa) ?? "";
        
        // Check cache first
        if (PatternMatchCache.TryGetGlob(pattern, str, out var cached))
        {
            ctx.SetInt64(cached ? 1 : 0);
            return;
        }

        bool result;
        if ((pa.Flags & MemFlags.Str) != 0 && pa.Z != null
            && (sa.Flags & MemFlags.Str) != 0 && sa.Z != null)
        {
            var pSpan = pa.Z.AsSpan(0, pa.N);
            var sSpan = sa.Z.AsSpan(0, sa.N);
            if (IsAscii(pSpan) && IsAscii(sSpan))
            {
                result = SatsaviUtil.Glob(pSpan, sSpan);
                ctx.SetInt64(result ? 1 : 0);
                PatternMatchCache.CacheGlob(pattern, str, result);
                return;
            }
        }

        result = GlobMatch(pattern, str);
        ctx.SetInt64(result ? 1 : 0);
    }

    internal static bool GlobMatch(string pattern, string text)
    {
        if (PatternMatchCache.TryGetGlob(pattern, text, out var cached))
            return cached;

        var result = GlobMatchImpl(pattern, text);
        PatternMatchCache.CacheGlob(pattern, text, result);
        return result;
    }

    private static bool GlobMatchImpl(string pattern, string text)
    {
        int pi = 0, ti = 0;
        while (pi < pattern.Length && ti < text.Length)
        {
            char pc = pattern[pi];
            if (pc == '*')
            {
                while (pi < pattern.Length && pattern[pi] == '*') pi++;
                if (pi == pattern.Length) return true;
                for (int k = ti; k <= text.Length; k++)
                    if (GlobMatchImpl(pattern[pi..], text[k..])) return true;
                return false;
            }
            if (pc == '?' || pc == text[ti]) { pi++; ti++; }
            else return false;
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length && ti == text.Length;
    }

    private static void LikeFunc(SatsaviContext ctx, Mem[] args)
    {
        var pa = args[0];
        var sa = args[1];
        bool caseSensitive = ctx.Db is global::SatsaviDB.SatsaviConnection conn && conn.CaseSensitiveLike;

        byte escByte = 0;
        bool hasEsc = args.Length >= 3 && !IsNull(args[2]);
        char? esc = null;
        if (hasEsc)
        {
            var es = Str(args[2]) ?? " ";
            esc = es.Length > 0 ? es[0] : (char?)null;
            if (esc.HasValue && esc.Value < 0x80) escByte = (byte)esc.Value;
        }

        string pattern = Str(pa) ?? "";
        string str = Str(sa) ?? "";

        if (!hasEsc && !caseSensitive)
        {
            if (PatternMatchCache.TryGetLike(pattern, str, out var cached))
            {
                ctx.SetInt64(cached ? 1 : 0);
                return;
            }
        }

        bool result;
        if ((pa.Flags & MemFlags.Str) != 0 && pa.Z != null
            && (sa.Flags & MemFlags.Str) != 0 && sa.Z != null
            && (!hasEsc || escByte != 0))
        {
            var pSpan = pa.Z.AsSpan(0, pa.N);
            var sSpan = sa.Z.AsSpan(0, sa.N);
            if (caseSensitive || (IsAscii(pSpan) && IsAscii(sSpan)))
            {
                result = SatsaviUtil.Like(pSpan, sSpan, escByte, caseSensitive);
                ctx.SetInt64(result ? 1 : 0);
                
                if (!hasEsc && !caseSensitive)
                    PatternMatchCache.CacheLike(pattern, str, result);
                
                return;
            }
        }

        result = LikeMatch(pattern, str, esc, caseSensitive);
        ctx.SetInt64(result ? 1 : 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAscii(ReadOnlySpan<byte> s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] >= 0x80) return false;
        return true;
    }

    internal static bool LikeMatch(string pattern, string text, char? escape, bool caseSensitive = false)
    {
        if (escape == null && !caseSensitive)
        {
            if (PatternMatchCache.TryGetLike(pattern, text, out var cached))
                return cached;
        }

        var result = LikeMatchImpl(pattern, text, escape, caseSensitive);

        if (escape == null && !caseSensitive)
            PatternMatchCache.CacheLike(pattern, text, result);

        return result;
    }

    private static bool LikeMatchImpl(string pattern, string text, char? escape, bool caseSensitive = false)
    {
        int pi = 0, ti = 0;
        while (pi < pattern.Length)
        {
            char pc = pattern[pi];
            if (escape.HasValue && pc == escape.Value)
            {
                pi++;
                if (pi >= pattern.Length) return false;
                char ep = pattern[pi];
                char et = ti < text.Length ? text[ti] : '\0';
                if (caseSensitive ? ep == et : char.ToUpperInvariant(ep) == char.ToUpperInvariant(et))
                { pi++; ti++; }
                else return false;
                continue;
            }
            if (pc == '%')
            {
                while (pi < pattern.Length && pattern[pi] == '%') pi++;
                if (pi == pattern.Length) return true;
                for (int k = ti; k <= text.Length; k++)
                    if (LikeMatchImpl(pattern[pi..], text[k..], escape, caseSensitive)) return true;
                return false;
            }
            if (pc == '_') { pi++; if (ti < text.Length) ti++; else return false; continue; }
            if (ti >= text.Length) return false;
            bool charsMatch = caseSensitive
                ? pc == text[ti]
                : char.ToUpperInvariant(pc) == char.ToUpperInvariant(text[ti]);
            if (!charsMatch) return false;
            pi++; ti++;
        }
        return ti == text.Length;
    }

    private static void Iif(SatsaviContext ctx, Mem[] args)
    {
        bool cond = !IsNull(args[0]) &&
            ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? args[0].I != 0 :
             (args[0].Flags & MemFlags.Real) != 0 ? args[0].R != 0.0 : (Str(args[0]) != "0"));
        Copy(cond ? args[1] : args[2], ref ctx.Result);
    }

    private static void ScalarMax(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0) { ctx.SetNull(); return; }
        Mem best = args[0];
        for (int i = 1; i < args.Length; i++)
            if (!IsNull(args[i]) && (IsNull(best) || MemCompare(args[i], best) > 0))
                best = args[i];
        Copy(best, ref ctx.Result);
    }

    private static void ScalarMin(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0) { ctx.SetNull(); return; }
        Mem best = args[0];
        for (int i = 1; i < args.Length; i++)
            if (!IsNull(args[i]) && (IsNull(best) || MemCompare(args[i], best) < 0))
                best = args[i];
        Copy(best, ref ctx.Result);
    }

    private static void Soundex(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = (Str(args[0]) ?? "").ToUpperInvariant();
        if (s.Length == 0) { ctx.SetText("?000"); return; }
        const string codes = "0120600122455012623010202";
        char first = s[0];
        var sb = new StringBuilder();
        sb.Append(first);
        char last = codes[first - 'A'];
        foreach (var c in s[1..])
        {
            if (c < 'A' || c > 'Z') continue;
            char code = codes[c - 'A'];
            if (code != '0' && code != last) { sb.Append(code); if (sb.Length == 4) break; }
            last = code;
        }
        while (sb.Length < 4) sb.Append('0');
        ctx.SetText(sb.ToString());
    }

    private static void Concat(SatsaviContext ctx, Mem[] args)
    {
        var sb = new StringBuilder();
        foreach (var m in args)
            if (!IsNull(m)) sb.Append(Str(m) ?? "");
        ctx.SetText(sb.ToString());
    }

    private static void ConcatWs(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 1 || IsNull(args[0])) { ctx.SetNull(); return; }
        string sep = Str(args[0]) ?? "";
        var sb = new StringBuilder();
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

    internal static double ParseDouble(Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        string? s = Str(m);
        if (s != null && double.TryParse(s, System.Globalization.NumberStyles.Float,
            CultureInfo.InvariantCulture, out double v)) return v;
        return 0.0;
    }

    internal static string? StrVal(Mem m) => Str(m);

    internal static void CopyMemToCtx(Mem m, SatsaviContext ctx)
    {
        if ((m.Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        if ((m.Flags & MemFlags.Real) != 0) { ctx.SetDouble(m.R); return; }
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) { ctx.SetInt64(m.I); return; }
        if ((m.Flags & MemFlags.Blob) != 0)
        {
            if (m.Z != null) ctx.SetBlob(m.Z.AsSpan(0, m.N).ToArray());
            else ctx.SetNull();
            return;
        }
        ctx.SetText(Str(m) ?? "");
    }

    internal static void Copy(Mem src, ref Mem dst)
    {
        dst.Release();
        dst.Flags = src.Flags & ~MemFlags.Dyn;
        dst.I = src.I;
        dst.R = src.R;
        dst.NZero = src.NZero;
        dst.Enc = src.Enc;
        dst.ESubtype = src.ESubtype;
        if (src.Z != null)
        {
            dst.Z = (byte[])src.Z.Clone();
            dst.N = src.N;
        }
    }

    internal static int MemCompare(Mem a, Mem b)
    {
        bool aN = (a.Flags & MemFlags.Null) != 0;
        bool bN = (b.Flags & MemFlags.Null) != 0;
        if (aN && bN) return 0;
        if (aN) return -1;
        if (bN) return 1;

        bool aInt = (a.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool bInt = (b.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool aReal = (a.Flags & MemFlags.Real) != 0;
        bool bReal = (b.Flags & MemFlags.Real) != 0;
        bool aNum = aInt || aReal;
        bool bNum = bInt || bReal;

        if (aNum && bNum)
        {
            if (aInt && bInt) return a.I.CompareTo(b.I);
            double da = aInt ? (double)a.I : a.R;
            double db = bInt ? (double)b.I : b.R;
            return da.CompareTo(db);
        }

        bool aStr = (a.Flags & MemFlags.Str) != 0;
        bool bStr = (b.Flags & MemFlags.Str) != 0;
        if (aStr && bStr)
        {
            ReadOnlySpan<byte> sa = a.Z != null ? a.Z.AsSpan(0, a.N) : ReadOnlySpan<byte>.Empty;
            ReadOnlySpan<byte> sb = b.Z != null ? b.Z.AsSpan(0, b.N) : ReadOnlySpan<byte>.Empty;
            return sa.SequenceCompareTo(sb);
        }

        if ((a.Flags & MemFlags.Blob) != 0 && (b.Flags & MemFlags.Blob) != 0)
        {
            return MemoryExtensions.SequenceCompareTo<byte>(
                a.Z.AsSpan(0, a.N), b.Z.AsSpan(0, b.N));
        }

        int TypeOrd(Mem m) =>
            (m.Flags & MemFlags.Null) != 0 ? 0 :
            (m.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0 ? 1 :
            (m.Flags & MemFlags.Str) != 0 ? 2 : 3;
        return TypeOrd(a).CompareTo(TypeOrd(b));
    }

    private static void MathCeil(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Ceiling(Dbl(args[0])));
    }
    private static void MathFloor(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Floor(Dbl(args[0])));
    }
    private static void MathTrunc(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Truncate(Dbl(args[0])));
    }
    private static void MathSqrt(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sqrt(Dbl(args[0])));
    }
    private static void MathCbrt(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Cbrt(Dbl(args[0])));
    }
    private static void MathPow(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Pow(Dbl(args[0]), Dbl(args[1])));
    }
    private static void MathExp(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Exp(Dbl(args[0])));
    }
    private static void MathLn(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log(Dbl(args[0])));
    }

    private static void MathLog(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 1)
        {
            if (IsNull(args[0])) { ctx.SetNull(); return; }
            ctx.SetDouble(Math.Log10(Dbl(args[0])));
        }
        else
        {
            if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
            double b = Dbl(args[0]);
            double x = Dbl(args[1]);
            ctx.SetDouble(Math.Log(x, b));
        }
    }
    private static void MathLog2(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log2(Dbl(args[0])));
    }
    private static void MathLog10(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Log10(Dbl(args[0])));
    }
    private static void MathPi(SatsaviContext ctx, Mem[] args)
        => ctx.SetDouble(Math.PI);

    private static void MathSin(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sin(Dbl(args[0])));
    }
    private static void MathCos(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Cos(Dbl(args[0])));
    }
    private static void MathTan(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Tan(Dbl(args[0])));
    }
    private static void MathAsin(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Asin(Dbl(args[0])));
    }
    private static void MathAcos(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Acos(Dbl(args[0])));
    }
    private static void MathAtan(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Atan(Dbl(args[0])));
    }
    private static void MathAtan2(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Atan2(Dbl(args[0]), Dbl(args[1])));
    }
    private static void MathDegrees(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Dbl(args[0]) * (180.0 / Math.PI));
    }
    private static void MathRadians(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        ctx.SetDouble(Dbl(args[0]) * (Math.PI / 180.0));
    }
    private static void MathCot(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        double t = Math.Tan(Dbl(args[0]));
        ctx.SetDouble(t == 0.0 ? double.NaN : 1.0 / t);
    }
    private static void MathMod(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        bool bothInt = (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 &&
                       (args[1].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (bothInt)
        {
            long b = args[1].I;
            if (b == 0) { ctx.SetNull(); return; }
            ctx.SetInt64(args[0].I % b);
        }
        else
        {
            double b2 = Dbl(args[1]);
            if (b2 == 0.0) { ctx.SetNull(); return; }
            ctx.SetDouble(Dbl(args[0]) % b2);
        }
    }
    private static void MathHypot(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.Sqrt(Dbl(args[0]) * Dbl(args[0]) + Dbl(args[1]) * Dbl(args[1])));
    }

    private static void LPad(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var len = (int)Int64(args[1]);
        string pad = args.Length > 2 ? (Str(args[2]) ?? " ") : " ";
        if (pad.Length == 0) pad = " ";
        if (s.Length >= len) { ctx.SetText(s[..len]); return; }
        var sb = new StringBuilder();
        while (sb.Length + s.Length < len)
            sb.Append(pad);
        string prefix = sb.ToString();
        ctx.SetText((prefix + s)[^len..]);
    }
    private static void RPad(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var len = (int)Int64(args[1]);
        string pad = args.Length > 2 ? (Str(args[2]) ?? " ") : " ";
        if (pad.Length == 0) pad = " ";
        if (s.Length >= len) { ctx.SetText(s[..len]); return; }
        var sb = new StringBuilder(s);
        while (sb.Length < len)
            sb.Append(pad);
        ctx.SetText(sb.ToString()[..len]);
    }
    private static void Repeat(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var n = (int)Int64(args[1]);
        if (n <= 0 || s.Length == 0) { ctx.SetText(""); return; }
        if (s.Length == 1) { ctx.SetText(new string(s[0], n)); return; }
        var sb = new StringBuilder(s.Length * n);
        for (int i = 0; i < n; i++) sb.Append(s);
        ctx.SetText(sb.ToString());
    }
    private static void Reverse(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        string s = Str(args[0]) ?? "";
        var arr = System.Globalization.StringInfo.GetTextElementEnumerator(s);
        var elems = new System.Collections.Generic.List<string>();
        while (arr.MoveNext()) elems.Add((string)arr.Current);
        elems.Reverse();
        ctx.SetText(string.Concat(elems));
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
        int start = args.Length > 2 ? Math.Max(0, (int)Int64(args[2]) - 1) : 0;
        int idx = hay.IndexOf(needle, start, StringComparison.Ordinal);
        ctx.SetInt64(idx < 0 ? 0 : idx + 1);
    }
    private static void MathRemainder(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0]) || IsNull(args[1])) { ctx.SetNull(); return; }
        ctx.SetDouble(Math.IEEERemainder(Dbl(args[0]), Dbl(args[1])));
    }
    private static void FnParseInt(SatsaviContext ctx, Mem[] args)
    {
        string s = Str(args[0]) ?? "";
        ctx.SetInt64(long.TryParse(s, out long v) ? v : 0);
    }
    private static void FnParseReal(SatsaviContext ctx, Mem[] args)
    {
        string s = Str(args[0]) ?? "";
        ctx.SetDouble(double.TryParse(s, System.Globalization.NumberStyles.Any,
            CultureInfo.InvariantCulture, out double v) ? v : 0.0);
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

    private static void FnRandom(SatsaviContext ctx, Mem[] args)
    {

        var buf = new byte[8];
        _rng.NextBytes(buf);
        ctx.SetInt64(System.BitConverter.ToInt64(buf, 0));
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
        catch { ctx.SetNull(); }
    }

    private static void MathSinh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Sinh(Dbl(args[0]))); }
    private static void MathCosh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Cosh(Dbl(args[0]))); }
    private static void MathTanh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Tanh(Dbl(args[0]))); }
    private static void MathAsinh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Asinh(Dbl(args[0]))); }
    private static void MathAcosh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Acosh(Dbl(args[0]))); }
    private static void MathAtanh(SatsaviContext ctx, Mem[] args)
    { if (IsNull(args[0])) ctx.SetNull(); else ctx.SetDouble(Math.Atanh(Dbl(args[0]))); }

    private static void Unistr(SatsaviContext ctx, Mem[] args)
    {
        if (IsNull(args[0])) { ctx.SetNull(); return; }
        var s = Str(args[0]) ?? "";
        var sb = new System.Text.StringBuilder(s.Length);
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
        return int.TryParse(s.Substring(pos, 4), System.Globalization.NumberStyles.HexNumber, null, out cp);
    }
    private static bool TryParseHex8(string s, int pos, out int cp)
    {
        cp = 0;
        if (pos + 8 > s.Length) return false;
        return int.TryParse(s.Substring(pos, 8), System.Globalization.NumberStyles.HexNumber, null, out cp)
               && cp <= 0x10FFFF;
    }

    private static void Subtype(SatsaviContext ctx, Mem[] args)
        => ctx.SetInt64(0);

    private static void SqliteOffset(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();

    private static void FtsMatch(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 3) { ctx.SetInt64(0); return; }
        var tableName = Str(args[0]);
        var rowid = (args[1].Flags & MemFlags.Int) != 0 ? args[1].I : (long?)null;
        var query = Str(args[2]);
        if (tableName == null || rowid == null || query == null) { ctx.SetInt64(0); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetInt64(1); return; }
        var ti = conn.Schema.FindTable(tableName);
        if (ti?.FtsIndex == null) { ctx.SetInt64(1); return; }
        var matches = ti.FtsIndex.Match(query);
        bool matched = matches.Any(r => r == rowid.Value);

        conn.LastFtsQuery = query;
        conn.LastFtsRowid = rowid.Value;
        ctx.SetInt64(matched ? 1 : 0);
    }


    private static void FnSqliteLog(SatsaviContext ctx, Mem[] args)
        => ctx.SetNull();


    private static void UnistrQuote(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) { ctx.SetText("NULL"); return; }
        string? s = StrVal(args[0]);
        if (s == null) { ctx.SetNull(); return; }
        var sb = new System.Text.StringBuilder("'");
        foreach (char c in s)
        {
            if (c == '\'') { sb.Append("''"); }
            else if (c < 0x80) { sb.Append(c); }
            else if (c <= 0xFFFF) { sb.Append($"\\u{(int)c:X4}"); }
            else { sb.Append($"\\U{(int)c:X8}"); }
        }
        sb.Append('\'');
        ctx.SetText(sb.ToString());
    }

    private static void FtsHighlight(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 4) { ctx.SetNull(); return; }
        string? tableName = StrVal(args[0]);
        int colNum = args[1].I > 0 ? (int)args[1].I : 0;
        string open = StrVal(args[2]) ?? "<b>";
        string close = StrVal(args[3]) ?? "</b>";

        if (tableName == null) { ctx.SetNull(); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetNull(); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.Schema.FindTable(tableName);
        if (ti?.FtsIndex == null || query == null) { ctx.SetNull(); return; }

        long? rowid = conn.LastFtsRowid;
        if (rowid == null) { ctx.SetNull(); return; }
        if (!ti.FtsIndex.Docs.TryGetValue(rowid.Value, out var vals) || colNum >= vals.Length)
        { ctx.SetNull(); return; }

        var text = vals[colNum] ?? "";
        var terms = ti.FtsIndex.ParseQueryTerms(query);
        var positions = ti.FtsIndex.FindMatchPositions(rowid.Value, terms)
            .Where(p => p.col == colNum).OrderBy(p => p.start).ToList();

        var sb = new System.Text.StringBuilder();
        int pos = 0;
        foreach (var (_, start, end) in positions)
        {
            if (start < pos) continue;
            sb.Append(text[pos..start]);
            sb.Append(open);
            sb.Append(text[start..end]);
            sb.Append(close);
            pos = end;
        }
        sb.Append(text[pos..]);
        ctx.SetText(sb.ToString());
    }

    private static void FtsSnippet(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 6) { ctx.SetNull(); return; }
        string? tableName = StrVal(args[0]);
        int colNum = args[1].I >= 0 ? (int)args[1].I : 0;
        string open = StrVal(args[2]) ?? "<b>";
        string close = StrVal(args[3]) ?? "</b>";
        string ellipsis = StrVal(args[4]) ?? "...";
        int tokenCount = args[5].I > 0 ? (int)args[5].I : 64;

        if (tableName == null) { ctx.SetNull(); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetNull(); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.Schema.FindTable(tableName);
        long? rowid = conn.LastFtsRowid;
        if (ti?.FtsIndex == null || query == null || rowid == null) { ctx.SetNull(); return; }

        if (!ti.FtsIndex.Docs.TryGetValue(rowid.Value, out var vals) || colNum >= vals.Length)
        { ctx.SetNull(); return; }

        var text = vals[colNum] ?? "";
        var terms = ti.FtsIndex.ParseQueryTerms(query);
        var positions = ti.FtsIndex.FindMatchPositions(rowid.Value, terms)
            .Where(p => p.col == colNum).OrderBy(p => p.start).ToList();

        if (positions.Count == 0)
        {
            var allWords = text.Split(' ');
            string excerpt = allWords.Length <= tokenCount ? text
                : string.Join(" ", allWords, 0, tokenCount) + ellipsis;
            ctx.SetText(excerpt);
            return;
        }

        int matchStart = positions[0].start;
        int matchEnd = positions[^1].end;

        int contextChars = tokenCount * 5;
        int snipStart = Math.Max(0, matchStart - contextChars / 2);
        int snipEnd = Math.Min(text.Length, matchEnd + contextChars / 2);

        while (snipStart > 0 && text[snipStart] != ' ') snipStart--;
        while (snipEnd < text.Length && text[snipEnd] != ' ') snipEnd++;

        var sb = new System.Text.StringBuilder();
        if (snipStart > 0) sb.Append(ellipsis);

        int pos = snipStart;
        foreach (var (_, start, end) in positions.Where(p => p.start >= snipStart && p.end <= snipEnd).OrderBy(p => p.start))
        {
            if (start < pos) continue;
            sb.Append(text[pos..start]);
            sb.Append(open);
            sb.Append(text[start..end]);
            sb.Append(close);
            pos = end;
        }
        sb.Append(text[pos..snipEnd]);
        if (snipEnd < text.Length) sb.Append(ellipsis);
        ctx.SetText(sb.ToString());
    }

    private static void FtsBm25(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 1) { ctx.SetDouble(0.0); return; }
        string? tableName = StrVal(args[0]);
        if (tableName == null) { ctx.SetDouble(0.0); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetDouble(0.0); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.Schema.FindTable(tableName);
        long? rowid = conn.LastFtsRowid;
        if (ti?.FtsIndex == null || query == null || rowid == null) { ctx.SetDouble(0.0); return; }

        var terms = ti.FtsIndex.ParseQueryTerms(query);
        double score = ti.FtsIndex.Bm25Score(rowid.Value, terms);
        ctx.SetDouble(score);
    }

    private static void Fts5Tokenize(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 1 || (args[0].Flags & MemFlags.Null) != 0)
        { ctx.SetNull(); return; }
        var text = args[0].Z != null
            ? System.Text.Encoding.UTF8.GetString(args[0].Z!, 0, args[0].N)
            : "";
        var tokens = global::SatsaviDB.Compiler.FtsIndex.Tokenize(text)
            .Select(t => global::SatsaviDB.Compiler.FtsIndex.PorterStem(t))
            .ToList();
        ctx.SetText(string.Join(" ", tokens));
    }
}

