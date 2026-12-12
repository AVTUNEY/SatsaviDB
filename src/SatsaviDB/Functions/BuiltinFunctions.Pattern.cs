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
    [ThreadStatic] private static StringBuilder? _ftsSnippetSb;

    private static bool IsBlobValue(in Mem value)
        => (value.Flags & (MemFlags.Blob | MemFlags.Null)) == MemFlags.Blob;

    private static void GlobFunc(SatsaviContext ctx, Mem[] args)
    {
        var pa = args[0];
        var sa = args[1];
        if (IsBlobValue(pa) || IsBlobValue(sa))
        {
            ctx.SetInt64(0);
            return;
        }
        if (IsNull(pa) || IsNull(sa))
        {
            ctx.SetNull();
            return;
        }
        if ((pa.Flags & MemFlags.Str) != 0 && pa.Z != null
            && (sa.Flags & MemFlags.Str) != 0 && sa.Z != null)
        {
            var pSpan = pa.Z.AsSpan(0, pa.N);
            var sSpan = sa.Z.AsSpan(0, sa.N);
            EnsurePatternLength(ctx, pSpan.Length);
            bool spanResult;
            if (IsAscii(pSpan) && IsAscii(sSpan))
                spanResult = SatsaviUtil.Glob(pSpan, sSpan);
            else
                spanResult = MatchUtf8(pSpan, sSpan, glob: true, escape: null, caseSensitive: true);
            ctx.SetInt64(spanResult ? 1 : 0);
            return;
        }

        string pattern = Str(pa) ?? "";
        EnsurePatternLength(ctx, pattern.Length);
        bool result = GlobMatch(pattern, Str(sa) ?? "");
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
        => GlobMatchCore(pattern.AsSpan(), text.AsSpan());

    private static bool IsSingleCharacter(Mem value)
    {
        if ((value.Flags & (MemFlags.Str | MemFlags.Blob)) == 0 || value.Z == null)
            return (Str(value) ?? string.Empty).Length == 1;

        int characters = 0;
        foreach (byte unit in value.Z.AsSpan(0, value.N))
        {
            if (unit == 0)
                break;
            if ((unit & 0xC0) != 0x80)
                characters++;
        }

        return characters == 1;
    }

    private static void LikeFunc(SatsaviContext ctx, Mem[] args)
    {
        var pa = args[0];
        var sa = args[1];
        if (IsBlobValue(pa) || IsBlobValue(sa))
        {
            ctx.SetInt64(0);
            return;
        }
        if (ctx.ArgCount >= 3 && !IsNull(args[2]) && !IsSingleCharacter(args[2]))
        {
            ctx.SetError("ESCAPE expression must be a single character");
            return;
        }
        if (IsNull(pa) || IsNull(sa) || (ctx.ArgCount >= 3 && IsNull(args[2])))
        {
            ctx.SetNull();
            return;
        }
        bool caseSensitive = ctx.Db is global::SatsaviDB.SatsaviConnection conn && conn.CaseSensitiveLike;

        byte escByte = 0;
        bool hasEsc = ctx.ArgCount >= 3 && !IsNull(args[2]);
        char? esc = null;
        if (hasEsc)
        {
            if (TryGetFirstUtf16CodeUnit(args[2], out char escapeCharacter))
            {
                esc = escapeCharacter;
            }
            else
            {
                var es = Str(args[2]) ?? " ";
                esc = es.Length > 0 ? es[0] : (char?)null;
            }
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
        if ((pa.Flags & MemFlags.Str) != 0 && pa.Z != null
            && (sa.Flags & MemFlags.Str) != 0 && sa.Z != null)
        {
            var pSpan = pa.Z.AsSpan(0, pa.N);
            var sSpan = sa.Z.AsSpan(0, sa.N);
            EnsurePatternLength(ctx, pSpan.Length);
            bool spanResult = IsAscii(pSpan) && IsAscii(sSpan) && (!hasEsc || escByte != 0)
                ? SatsaviUtil.Like(pSpan, sSpan, escByte, caseSensitive)
                : MatchUtf8(pSpan, sSpan, glob: false, esc, caseSensitive);
            ctx.SetInt64(spanResult ? 1 : 0);
            return;
        }

        string pattern = Str(pa) ?? "";
        EnsurePatternLength(ctx, pattern.Length);
        bool result = LikeMatch(pattern, Str(sa) ?? "", esc, caseSensitive);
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
        => LikeMatchCore(pattern.AsSpan(), text.AsSpan(), escape, caseSensitive);

    private static bool MatchUtf8(
        ReadOnlySpan<byte> pattern,
        ReadOnlySpan<byte> text,
        bool glob,
        char? escape,
        bool caseSensitive)
    {
        int patternChars = Encoding.UTF8.GetCharCount(pattern);
        int textChars = Encoding.UTF8.GetCharCount(text);
        char[]? patternArray = null;
        char[]? textArray = null;
        Span<char> decodedPattern = patternChars <= 256
            ? stackalloc char[patternChars]
            : (patternArray = ArrayPool<char>.Shared.Rent(patternChars)).AsSpan(0, patternChars);
        Span<char> decodedText = textChars <= 256
            ? stackalloc char[textChars]
            : (textArray = ArrayPool<char>.Shared.Rent(textChars)).AsSpan(0, textChars);
        try
        {
            Encoding.UTF8.GetChars(pattern, decodedPattern);
            Encoding.UTF8.GetChars(text, decodedText);
            return glob
                ? GlobMatchCore(decodedPattern, decodedText)
                : LikeMatchCore(decodedPattern, decodedText, escape, caseSensitive);
        }
        finally
        {
            if (patternArray != null)
                ArrayPool<char>.Shared.Return(patternArray, clearArray: true);
            if (textArray != null)
                ArrayPool<char>.Shared.Return(textArray, clearArray: true);
        }
    }

    private static bool LikeMatchCore(
        ReadOnlySpan<char> pattern,
        ReadOnlySpan<char> text,
        char? escape,
        bool caseSensitive)
    {
        int patternIndex = 0;
        int textIndex = 0;
        int starPattern = -1;
        int starText = -1;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length)
            {
                char current = pattern[patternIndex];
                if (escape.HasValue && current == escape.Value)
                {
                    if (patternIndex + 1 < pattern.Length &&
                        CharsEqual(pattern[patternIndex + 1], text[textIndex], caseSensitive))
                    {
                        patternIndex += 2;
                        textIndex++;
                        continue;
                    }
                }
                else if (current == '_')
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
                else if (current == '%')
                {
                    do { patternIndex++; }
                    while (patternIndex < pattern.Length && pattern[patternIndex] == '%');
                    starPattern = patternIndex;
                    starText = textIndex;
                    if (patternIndex == pattern.Length) return true;
                    continue;
                }
                else if (CharsEqual(current, text[textIndex], caseSensitive))
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
            }

            if (starPattern < 0)
                return false;
            patternIndex = starPattern;
            textIndex = ++starText;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '%')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    private static bool GlobMatchCore(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int patternIndex = 0;
        int textIndex = 0;
        int starPattern = -1;
        int starText = -1;

        while (textIndex < text.Length)
        {
            if (patternIndex < pattern.Length)
            {
                char current = pattern[patternIndex];
                if (current == '*')
                {
                    do { patternIndex++; }
                    while (patternIndex < pattern.Length && pattern[patternIndex] == '*');
                    starPattern = patternIndex;
                    starText = textIndex;
                    if (patternIndex == pattern.Length) return true;
                    continue;
                }
                if (current == '?')
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
                if (current == '[' &&
                    TryMatchGlobClass(pattern, patternIndex, text[textIndex], out int nextPattern, out bool matched))
                {
                    if (matched)
                    {
                        patternIndex = nextPattern;
                        textIndex++;
                        continue;
                    }
                }
                else if (current == text[textIndex])
                {
                    patternIndex++;
                    textIndex++;
                    continue;
                }
            }

            if (starPattern < 0)
                return false;
            patternIndex = starPattern;
            textIndex = ++starText;
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    private static bool TryMatchGlobClass(
        ReadOnlySpan<char> pattern,
        int openIndex,
        char value,
        out int nextPattern,
        out bool matched)
    {
        int index = openIndex + 1;
        bool negate = index < pattern.Length && pattern[index] == '^';
        if (negate) index++;
        bool found = false;
        while (index < pattern.Length && pattern[index] != ']')
        {
            if (index + 2 < pattern.Length && pattern[index + 1] == '-')
            {
                if (value >= pattern[index] && value <= pattern[index + 2]) found = true;
                index += 3;
            }
            else
            {
                if (pattern[index] == value) found = true;
                index++;
            }
        }
        nextPattern = index < pattern.Length ? index + 1 : index;
        matched = found != negate;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CharsEqual(char left, char right, bool caseSensitive)
        => caseSensitive
            ? left == right
            : char.ToUpperInvariant(left) == char.ToUpperInvariant(right);

    private static void EnsurePatternLength(SatsaviContext context, int length)
    {
        if (length > SatsaviLimits.MaxLikePatternLength)
            context.SetError("LIKE or GLOB pattern too complex");
    }

    private static bool TryGetFirstUtf16CodeUnit(in Mem value, out char character)
    {
        if ((value.Flags & MemFlags.Str) == 0 || value.Z == null || value.N == 0)
        {
            character = default;
            return false;
        }

        OperationStatus status = Rune.DecodeFromUtf8(
            value.Z.AsSpan(0, value.N),
            out Rune rune,
            out _);
        if (status != OperationStatus.Done)
        {
            character = '\uFFFD';
            return true;
        }

        int scalar = rune.Value;
        character = scalar <= char.MaxValue
            ? (char)scalar
            : (char)(((scalar - 0x10000) >> 10) + 0xD800);
        return true;
    }

    private static void FtsMatch(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 3) { ctx.SetInt64(0); return; }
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
        var ti = conn.FindFtsTable(tableName);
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
        if (ctx.ArgCount < 4) { ctx.SetNull(); return; }
        string? tableName = StrVal(args[0]);
        int colNum = args[1].I > 0 ? (int)args[1].I : 0;
        string open = StrVal(args[2]) ?? "<b>";
        string close = StrVal(args[3]) ?? "</b>";

        if (tableName == null) { ctx.SetNull(); return; }
        if (ctx.Db is not SatsaviConnection conn) { ctx.SetNull(); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.FindFtsTable(tableName);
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
        if (ctx.ArgCount < 6) { ctx.SetNull(); return; }
        string? tableName = StrVal(args[0]);
        int colNum = args[1].I >= 0 ? (int)args[1].I : 0;
        string open = StrVal(args[2]) ?? "<b>";
        string close = StrVal(args[3]) ?? "</b>";
        string ellipsis = StrVal(args[4]) ?? "...";
        int tokenCount = args[5].I > 0 ? (int)args[5].I : 64;

        if (tableName == null) { ctx.SetNull(); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetNull(); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.FindFtsTable(tableName);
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
        if (ctx.ArgCount < 1) { ctx.SetDouble(0.0); return; }
        string? tableName = StrVal(args[0]);
        if (tableName == null) { ctx.SetDouble(0.0); return; }
        if (ctx.Db is not global::SatsaviDB.SatsaviConnection conn) { ctx.SetDouble(0.0); return; }

        var query = conn.LastFtsQuery;
        var ti = conn.FindFtsTable(tableName);
        long? rowid = conn.LastFtsRowid;
        if (ti?.FtsIndex == null || query == null || rowid == null) { ctx.SetDouble(0.0); return; }

        var terms = ti.FtsIndex.ParseQueryTerms(query);
        double score = ti.FtsIndex.Bm25Score(rowid.Value, terms);
        ctx.SetDouble(score);
    }

    private static void Fts5Tokenize(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 1 || (args[0].Flags & MemFlags.Null) != 0)
        { ctx.SetNull(); return; }
        var text = args[0].Z != null
            ? System.Text.Encoding.UTF8.GetString(args[0].Z!, 0, args[0].N)
            : "";
        var tokens = FtsIndex.Tokenize(text)
            .Select(t => FtsIndex.PorterStem(t));
        ctx.SetText(string.Join(" ", tokens));
    }
}
