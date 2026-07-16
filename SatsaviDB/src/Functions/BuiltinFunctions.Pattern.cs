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

internal static partial class BuiltinFunctions
{
    [ThreadStatic] private static StringBuilder? _ftsSnippetSb;

    private static void GlobFunc(SatsaviContext ctx, Mem[] args)
    {
        var pa = args[0];
        var sa = args[1];

        string pattern = Str(pa) ?? "";
        string str = Str(sa) ?? "";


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
        => GlobMatchCore(pattern, 0, text, 0);

    private static bool GlobMatchCore(string pat, int pi, string txt, int ti)
    {
        while (pi < pat.Length && ti < txt.Length)
        {
            char pc = pat[pi];
            if (pc == '*')
            {
                while (pi < pat.Length && pat[pi] == '*') pi++;
                if (pi == pat.Length) return true;
                for (int k = ti; k <= txt.Length; k++)
                    if (GlobMatchCore(pat, pi, txt, k)) return true;
                return false;
            }
            if (pc == '?' || pc == txt[ti]) { pi++; ti++; }
            else return false;
        }
        while (pi < pat.Length && pat[pi] == '*') pi++;
        return pi == pat.Length && ti == txt.Length;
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

        if (!hasEsc
            && (pa.Flags & MemFlags.Str) != 0 && pa.Z != null
            && (sa.Flags & MemFlags.Str) != 0 && sa.Z != null)
        {
            var pSpan = pa.Z.AsSpan(0, pa.N);
            if (TryGetSimpleLikePrefix(pSpan, out var prefix))
            {
                var sSpan = sa.Z.AsSpan(0, sa.N);
                bool fastResult = LikePrefixMatch(prefix, sSpan, caseSensitive);
                ctx.SetInt64(fastResult ? 1 : 0);
                return;
            }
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

    private static bool TryGetSimpleLikePrefix(ReadOnlySpan<byte> pattern, out ReadOnlySpan<byte> prefix)
    {
        prefix = default;
        if (pattern.Length == 0 || pattern[^1] != (byte)'%')
            return false;

        for (int i = 0; i < pattern.Length - 1; i++)
        {
            byte b = pattern[i];
            if (b == (byte)'%' || b == (byte)'_' || b >= 0x80)
                return false;
        }

        prefix = pattern[..^1];
        return true;
    }

    private static bool LikePrefixMatch(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> text, bool caseSensitive)
    {
        if (prefix.Length > text.Length)
            return false;

        if (caseSensitive)
            return text[..prefix.Length].SequenceEqual(prefix);

        for (int i = 0; i < prefix.Length; i++)
        {
            byte a = prefix[i];
            byte b = text[i];
            if (b >= 0x80)
                return false;
            if (a >= (byte)'A' && a <= (byte)'Z') a = (byte)(a + 32);
            if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
            if (a != b)
                return false;
        }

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
        if (!caseSensitive)
        {
            var upperEsc = escape.HasValue ? char.ToUpperInvariant(escape.Value) : (char?)null;
            return LikeMatchCore(pattern.ToUpperInvariant(), 0, text.ToUpperInvariant(), 0, upperEsc, true);
        }
        return LikeMatchCore(pattern, 0, text, 0, escape, caseSensitive);
    }

    private static bool LikeMatchCore(string pat, int pi, string txt, int ti, char? escape, bool caseSensitive)
    {
        while (pi < pat.Length)
        {
            char pc = pat[pi];
            if (escape.HasValue && pc == escape.Value)
            {
                pi++;
                if (pi >= pat.Length) return false;
                char ep = pat[pi];
                char et = ti < txt.Length ? txt[ti] : '\0';
                if (caseSensitive ? ep == et : char.ToUpperInvariant(ep) == char.ToUpperInvariant(et))
                { pi++; ti++; }
                else return false;
                continue;
            }
            if (pc == '%')
            {
                while (pi < pat.Length && pat[pi] == '%') pi++;
                if (pi == pat.Length) return true;
                for (int k = ti; k <= txt.Length; k++)
                    if (LikeMatchCore(pat, pi, txt, k, escape, caseSensitive)) return true;
                return false;
            }
            if (pc == '_') { pi++; if (ti < txt.Length) ti++; else return false; continue; }
            if (ti >= txt.Length) return false;
            bool charsMatch = caseSensitive
                ? pc == txt[ti]
                : char.ToUpperInvariant(pc) == char.ToUpperInvariant(txt[ti]);
            if (!charsMatch) return false;
            pi++; ti++;
        }
        return ti == txt.Length;
    }

    private static void FtsMatch(SatsaviContext ctx, Mem[] args)
    {
        if (args.Length < 3) { ctx.SetInt64(0); return; }
        var rowid = (args[1].Flags & MemFlags.Int) != 0 ? args[1].I : (long?)null;
        if (rowid == null) { ctx.SetInt64(0); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetInt64(1); return; }

        if ((args[0].Flags & MemFlags.Str) != 0 && args[0].Z != null &&
            (args[2].Flags & MemFlags.Str) != 0 && args[2].Z != null &&
            conn.TryGetCachedFtsMatch(
                args[0].Z.AsSpan(0, args[0].N),
                args[2].Z.AsSpan(0, args[2].N),
                out var cachedMatches))
        {
            conn.LastFtsRowid = rowid.Value;
            ctx.SetInt64(cachedMatches!.Contains(rowid.Value) ? 1 : 0);
            return;
        }

        var tableName = Str(args[0]);
        var query = Str(args[2]);
        if (tableName == null || query == null) { ctx.SetInt64(0); return; }
        var ti = conn.Schema.FindTable(tableName);
        if (ti?.FtsIndex == null) { ctx.SetInt64(1); return; }
        if (!conn.TryGetCachedFtsMatch(tableName, query, out var matches))
        {
            matches = ti.FtsIndex.Match(query);
            conn.CacheFtsMatch(tableName, query, matches);
        }
        bool matched = matches!.Contains(rowid.Value);

        conn.LastFtsQuery = query;
        conn.LastFtsRowid = rowid.Value;
        ctx.SetInt64(matched ? 1 : 0);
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
        var allPos1 = ti.FtsIndex.FindMatchPositions(rowid.Value, terms);
        var positions = new List<(int col, int start, int end)>(allPos1.Count);
        foreach (var p in allPos1)
            if (p.col == colNum) positions.Add(p);
        positions.Sort(static (a, b) => a.start.CompareTo(b.start));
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
        var allPos2 = ti.FtsIndex.FindMatchPositions(rowid.Value, terms);
        var positions = new List<(int col, int start, int end)>(allPos2.Count);
        foreach (var p in allPos2)
            if (p.col == colNum) positions.Add(p);
        positions.Sort(static (a, b) => a.start.CompareTo(b.start));

        if (positions.Count == 0)
        {
            int spaceCount = 0, cutPos = -1;
            for (int si = 0; si < text.Length; si++)
            {
                if (text[si] == ' ' && ++spaceCount == tokenCount) { cutPos = si; break; }
            }
            string excerpt = cutPos < 0 ? text
                : string.Concat(text.AsSpan(0, cutPos), (ReadOnlySpan<char>)ellipsis);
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

        var sb = _ftsSnippetSb ??= new StringBuilder(256);
        sb.Clear();
        if (snipStart > 0) sb.Append(ellipsis);

        int pos = snipStart;
        foreach (var (_, start, end) in positions)
        {
            if (start < snipStart || end > snipEnd) continue;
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
            .Select(t => global::SatsaviDB.Compiler.FtsIndex.PorterStem(t));
        ctx.SetText(string.Join(" ", tokens));
    }
}
