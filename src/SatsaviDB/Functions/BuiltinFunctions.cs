using System;
using System.Buffers;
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
        R(FunctionRegistry.ScalarMaxName, -1, ScalarMax);
        R("min", -1, ScalarMin);
        R(FunctionRegistry.ScalarMinName, -1, ScalarMin);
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

    private static readonly Random _rng = new();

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

    private static bool IsNull(in Mem m) => (m.Flags & MemFlags.Null) != 0;

    internal static double ParseDouble(in Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        string? s = Str(m);
        if (s != null && double.TryParse(s, System.Globalization.NumberStyles.Float,
            CultureInfo.InvariantCulture, out double v)) return v;
        return 0.0;
    }

    internal static string? StrVal(in Mem m) => Str(m);

    internal static void CopyMemToCtx(in Mem m, SatsaviContext ctx)
    {
        if ((m.Flags & MemFlags.Null) != 0) { ctx.SetNull(); return; }
        if ((m.Flags & MemFlags.Real) != 0) { ctx.SetDouble(m.R); return; }
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) { ctx.SetInt64(m.I); return; }
        if ((m.Flags & MemFlags.Blob) != 0)
        {
            if (m.Z != null) ctx.SetBlobSpan(m.Z.AsSpan(0, m.N));
            else ctx.SetNull();
            return;
        }
        ctx.SetText(Str(m) ?? "");
    }

    internal static void Copy(in Mem src, ref Mem dst)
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
            byte[] buf = new byte[src.N];
            src.Z.AsSpan(0, src.N).CopyTo(buf);
            dst.Z = buf;
            dst.N = src.N;
            dst.Flags |= MemFlags.Dyn;
            dst.XDel = null;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void ShallowCopyMem(in Mem src, ref Mem dst)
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

    internal static int MemCompare(in Mem a, in Mem b)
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

        static int TypeOrd(in Mem m) =>
            (m.Flags & MemFlags.Null) != 0 ? 0 :
            (m.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0 ? 1 :
            (m.Flags & MemFlags.Str) != 0 ? 2 : 3;
        return TypeOrd(in a).CompareTo(TypeOrd(in b));
    }
}
