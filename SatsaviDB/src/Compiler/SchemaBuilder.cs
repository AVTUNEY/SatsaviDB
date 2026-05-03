using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SatsaviDB.Utils.Simd;

namespace SatsaviDB.Compiler;

public class ColumnInfo
{
    public string Name = "";
    public string? TypeName;
    public int Index;
    public bool NotNull;
    public bool PrimaryKey;
    public string? Collation;
    public Expr? GeneratedExpr;
    public bool IsStored;
    public bool IsGenerated;
    public Expr? DefaultExpr;
    public string? DefaultValue;
}

public class ForeignKeyInfo
{
    public int LocalColIndex;
    public string ParentTable = "";
    public int ParentColIdx = -1;
    public string? ParentColName;
    public FkAction OnDelete;
    public FkAction OnUpdate;
    public bool Deferrable;
    public bool InitiallyDeferred;
}

public class TableInfo
{
    public string Name = "";
    public string Schema = "main";
    public List<ColumnInfo> Columns = new();
    public bool IsView;
    public string? ViewSql;
    public int RootPage;
    public List<ForeignKeyInfo> ForeignKeys = new();
    public List<Expr> CheckExprs = new();
    public bool WithoutRowid;
    public bool IsStrict;
    public int PkColumnIndex = -1;
    public bool IsFts5;
    public bool IsRTree;
    public bool IsFts5Vocab;
    public string? Fts5VocabSource;
    public FtsIndex? FtsIndex;
    public RTreeIndex? RTreeIndex;

    public ColumnInfo? FindColumn(string name)
    {
        foreach (var c in Columns)
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                return c;
        return null;
    }

    public int ColumnIndex(string name)
    {
        for (int i = 0; i < Columns.Count; i++)
            if (string.Equals(Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

public class FtsIndex
{
    public List<string> ContentColumns = new();
    public Dictionary<string, SortedSet<long>> Inverted =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, string[]> Docs = new();
    public Dictionary<long, int> DocLengths = new();
    public double AvgDocLength;

    public void Index(long rowid, string[] vals)
    {
        Docs[rowid] = vals;
        int tokCount = 0;
        foreach (var val in vals)
        {
            if (val == null) continue;
            foreach (var token in Tokenize(val))
            {
                if (!Inverted.TryGetValue(token, out var set))
                    Inverted[token] = set = new SortedSet<long>();
                set.Add(rowid);
                tokCount++;
            }
        }
        DocLengths[rowid] = tokCount;
        AvgDocLength = DocLengths.Count == 0 ? 0 :
            (double)DocLengths.Values.Sum() / DocLengths.Count;
    }

    public void Remove(long rowid)
    {
        if (!Docs.TryGetValue(rowid, out var vals)) return;
        Docs.Remove(rowid);
        DocLengths.Remove(rowid);
        foreach (var val in vals)
        {
            if (val == null) continue;
            foreach (var token in Tokenize(val))
            {
                if (Inverted.TryGetValue(token, out var set))
                    set.Remove(rowid);
            }
        }
        AvgDocLength = DocLengths.Count == 0 ? 0 :
            (double)DocLengths.Values.Sum() / DocLengths.Count;
    }

    public IEnumerable<long> Match(string query)
    {
        var parsed = ParseQuery(query);
        if (parsed == null) return Enumerable.Empty<long>();
        return EvalQuery(parsed);
    }

    public double Bm25Score(long rowid, IEnumerable<string> queryTerms, double k1 = 1.2, double b = 0.75)
    {
        double score = 0.0;
        int docLen = DocLengths.TryGetValue(rowid, out var dl) ? dl : 0;
        int N = Docs.Count;
        if (N == 0) return 0.0;
        foreach (var term in queryTerms)
        {
            var toks = MatchingTokens(term);
            int tf = 0;
            if (Docs.TryGetValue(rowid, out var vals))
            {
                foreach (var val in vals)
                    if (val != null)
                        tf += Tokenize(val).Count(t => toks.Contains(t));
            }
            int df = toks.Sum(tok => Inverted.TryGetValue(tok, out var s) ? s.Count : 0);
            if (df == 0 || tf == 0) continue;
            double idf = Math.Log((N - df + 0.5) / (df + 0.5) + 1.0);
            double normTf = tf * (k1 + 1) / (tf + k1 * (1 - b + b * docLen / Math.Max(1, AvgDocLength)));
            score += idf * normTf;
        }
        return -score;
    }

    public List<(int col, int start, int end)> FindMatchPositions(long rowid, IEnumerable<string> queryTerms)
    {
        var result = new List<(int col, int start, int end)>();
        if (!Docs.TryGetValue(rowid, out var vals)) return result;
        var termSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var qt in queryTerms)
            foreach (var t in MatchingTokens(qt)) termSet.Add(t);

        for (int ci = 0; ci < vals.Length; ci++)
        {
            var val = vals[ci];
            if (val == null) continue;
            int start = -1;
            for (int i = 0; i <= val.Length; i++)
            {
                bool isAlpha = i < val.Length && (char.IsLetterOrDigit(val[i]) || val[i] == '_');
                if (isAlpha && start < 0) start = i;
                else if (!isAlpha && start >= 0)
                {
                    var tok = val[start..i].ToLowerInvariant();
                    if (termSet.Contains(tok))
                        result.Add((ci, start, i));
                    start = -1;
                }
            }
        }
        return result;
    }

    public List<string> ParseQueryTerms(string query)
    {
        var terms = new List<string>();
        var node = ParseQuery(query);
        CollectTerms(node, terms);
        return terms;
    }

    private static void CollectTerms(QueryNode? node, List<string> terms)
    {
        if (node == null) return;
        if (node.Kind == QueryNodeKind.Term) { terms.Add(node.Term!); return; }
        CollectTerms(node.Left, terms);
        CollectTerms(node.Right, terms);
        if (node.Kind == QueryNodeKind.Not) CollectTerms(node.Right, terms);
    }

    private IEnumerable<string> MatchingTokens(string term)
    {
        if (term.EndsWith("*"))
        {
            var prefix = PorterStem(term[..^1].ToLowerInvariant());
            return Inverted.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        var stemmed = PorterStem(term.ToLowerInvariant());
        return Inverted.ContainsKey(stemmed) ? new[] { stemmed } : Array.Empty<string>();
    }

    private IEnumerable<long> EvalQuery(QueryNode node)
    {
        switch (node.Kind)
        {
            case QueryNodeKind.Term:
                {
                    var toks = MatchingTokens(node.Term!);
                    IEnumerable<long>? result = null;
                    foreach (var tok in toks)
                    {
                        var hits = Inverted.TryGetValue(tok, out var set)
                            ? (IEnumerable<long>)set : Enumerable.Empty<long>();
                        result = result == null ? hits : result.Union(hits);
                    }
                    return result ?? Enumerable.Empty<long>();
                }
            case QueryNodeKind.Phrase:
                return EvalPhrase(node.PhraseTerms!);
            case QueryNodeKind.And:
                return EvalQuery(node.Left!).Intersect(EvalQuery(node.Right!));
            case QueryNodeKind.Or:
                return EvalQuery(node.Left!).Union(EvalQuery(node.Right!));
            case QueryNodeKind.Not:
                {
                    var all = new HashSet<long>(Docs.Keys);
                    all.ExceptWith(EvalQuery(node.Right!));
                    return EvalQuery(node.Left!).Intersect(all);
                }
            default:
                return Enumerable.Empty<long>();
        }
    }

    private IEnumerable<long> EvalPhrase(List<string> terms)
    {
        IEnumerable<long>? candidates = null;
        foreach (var t in terms)
        {
            var stemmed = PorterStem(t.ToLowerInvariant());
            var hits = Inverted.TryGetValue(stemmed, out var s)
                ? (IEnumerable<long>)s : Enumerable.Empty<long>();
            candidates = candidates == null ? hits : candidates.Intersect(hits);
        }
        if (candidates == null) yield break;

        var stemmedPhraseTerms = new List<string>(terms.Count);
        for (int t = 0; t < terms.Count; t++)
            stemmedPhraseTerms.Add(PorterStem(terms[t].ToLowerInvariant()));

        foreach (var rowid in candidates)
        {
            if (!Docs.TryGetValue(rowid, out var vals)) continue;
            foreach (var val in vals)
            {
                if (val == null) continue;
                var tokens = new List<string>();
                foreach (var tk in Tokenize(val)) tokens.Add(tk);
                for (int i = 0; i <= tokens.Count - stemmedPhraseTerms.Count; i++)
                {
                    bool match = true;
                    for (int j = 0; j < stemmedPhraseTerms.Count; j++)
                        if (!string.Equals(tokens[i + j], stemmedPhraseTerms[j], StringComparison.OrdinalIgnoreCase))
                        { match = false; break; }
                    if (match) { yield return rowid; goto nextDoc; }
                }
            }
        nextDoc:;
        }
    }

    private enum QueryNodeKind { Term, Phrase, And, Or, Not }
    private class QueryNode
    {
        public QueryNodeKind Kind;
        public string? Term;
        public List<string>? PhraseTerms;
        public QueryNode? Left, Right;
    }

    private QueryNode? ParseQuery(string query)
    {
        var tokens = TokenizeQuery(query);
        int pos = 0;
        return ParseOr(tokens, ref pos);
    }

    private QueryNode? ParseOr(List<string> toks, ref int pos)
    {
        var left = ParseAnd(toks, ref pos);
        while (pos < toks.Count && string.Equals(toks[pos], "OR", StringComparison.OrdinalIgnoreCase))
        {
            pos++;
            var right = ParseAnd(toks, ref pos);
            left = new QueryNode { Kind = QueryNodeKind.Or, Left = left, Right = right };
        }
        return left;
    }

    private QueryNode? ParseAnd(List<string> toks, ref int pos)
    {
        var left = ParseNot(toks, ref pos);
        while (pos < toks.Count &&
               !string.Equals(toks[pos], "OR", StringComparison.OrdinalIgnoreCase) &&
               toks[pos] != ")")
        {
            if (string.Equals(toks[pos], "AND", StringComparison.OrdinalIgnoreCase)) pos++;
            var right = ParseNot(toks, ref pos);
            if (right == null) break;
            left = new QueryNode { Kind = QueryNodeKind.And, Left = left, Right = right };
        }
        return left;
    }

    private QueryNode? ParseNot(List<string> toks, ref int pos)
    {
        if (pos < toks.Count && string.Equals(toks[pos], "NOT", StringComparison.OrdinalIgnoreCase))
        {
            pos++;
            var sub = ParseAtom(toks, ref pos);
            return new QueryNode
            {
                Kind = QueryNodeKind.Not,
                Left = new QueryNode { Kind = QueryNodeKind.Term, Term = "" },
                Right = sub
            };
        }
        if (pos < toks.Count && toks[pos] == "-")
        {
            pos++;
            var sub = ParseAtom(toks, ref pos);
            return new QueryNode
            {
                Kind = QueryNodeKind.Not,
                Left = new QueryNode { Kind = QueryNodeKind.Term, Term = "" },
                Right = sub
            };
        }
        return ParseAtom(toks, ref pos);
    }

    private QueryNode? ParseAtom(List<string> toks, ref int pos)
    {
        if (pos >= toks.Count) return null;
        if (toks[pos] == "(")
        {
            pos++;
            var inner = ParseOr(toks, ref pos);
            if (pos < toks.Count && toks[pos] == ")") pos++;
            return inner;
        }
        if (toks[pos].StartsWith("\""))
        {
            var phrase = toks[pos].Trim('"');
            pos++;
            var phraseTerms = Tokenize(phrase).Select(t => PorterStem(t)).ToList();
            return new QueryNode { Kind = QueryNodeKind.Phrase, PhraseTerms = phraseTerms };
        }
        var t = toks[pos++];
        return new QueryNode { Kind = QueryNodeKind.Term, Term = t };
    }

    private static List<string> TokenizeQuery(string query)
    {
        var result = new List<string>();
        int i = 0;
        while (i < query.Length)
        {
            if (char.IsWhiteSpace(query[i])) { i++; continue; }
            if (query[i] == '"')
            {
                int end = query.IndexOf('"', i + 1);
                if (end < 0) end = query.Length;
                result.Add(query[i..(end + 1)]);
                i = end + 1;
                continue;
            }
            if (query[i] == '(' || query[i] == ')' || query[i] == '-')
            {
                result.Add(query[i].ToString());
                i++;
                continue;
            }
            int start = i;
            while (i < query.Length && !char.IsWhiteSpace(query[i]) &&
                   query[i] != '(' && query[i] != ')')
                i++;
            result.Add(query[start..i]);
        }
        return result;
    }

    public static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isAlpha = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
            if (isAlpha && start < 0) start = i;
            else if (!isAlpha && start >= 0)
            {
                yield return PorterStem(text[start..i].ToLowerInvariant());
                start = -1;
            }
        }
    }

    public static string PorterStem(string word)
    {
        if (word.Length <= 2) return word;
        if (word.EndsWith("sses")) word = word[..^2];
        else if (word.EndsWith("ies")) word = word[..^2];
        else if (word.EndsWith("ss")) { }
        else if (word.EndsWith("s") && word.Length > 2) word = word[..^1];
        bool step1bDone = false;
        if (word.EndsWith("eed") && MeasureM(word[..^3]) > 0) { word = word[..^1]; }
        else if (word.EndsWith("ed") && ContainsVowel(word[..^2]))
        { word = word[..^2]; step1bDone = true; }
        else if (word.EndsWith("ing") && ContainsVowel(word[..^3]))
        { word = word[..^3]; step1bDone = true; }
        if (step1bDone)
        {
            if (word.EndsWith("at") || word.EndsWith("bl") || word.EndsWith("iz")) word += "e";
            else if (word.Length > 1 && IsDoubleConsonant(word) &&
                     !word.EndsWith("l") && !word.EndsWith("s") && !word.EndsWith("z"))
                word = word[..^1];
            else if (MeasureM(word) == 1 && EndsWithCvc(word)) word += "e";
        }
        if (word.EndsWith("y") && ContainsVowel(word[..^1])) word = word[..^1] + "i";
        word = ApplyStep2(word);
        word = ApplyStep3(word);
        word = ApplyStep4(word);
        if (word.EndsWith("e"))
        {
            var stem = word[..^1];
            if (MeasureM(stem) > 1) word = stem;
            else if (MeasureM(stem) == 1 && !EndsWithCvc(stem)) word = stem;
        }
        if (MeasureM(word) > 1 && IsDoubleConsonant(word) && word.EndsWith("l"))
            word = word[..^1];
        return word;
    }

    private static bool IsVowel(char c) => "aeiou".IndexOf(c) >= 0;

    private static bool ContainsVowel(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (i == 0 ? IsVowel(c) : (IsVowel(c) || (c == 'y' && !IsVowel(s[i - 1]))))
                return true;
        }
        return false;
    }

    private static bool IsConsonant(string s, int i)
    {
        char c = s[i];
        if (IsVowel(c)) return false;
        if (c == 'y') return i == 0 || !IsConsonant(s, i - 1);
        return true;
    }

    private static int MeasureM(string s)
    {
        int m = 0, i = 0, len = s.Length;
        while (i < len && IsConsonant(s, i)) i++;
        while (i < len)
        {
            while (i < len && !IsConsonant(s, i)) i++;
            while (i < len && IsConsonant(s, i)) i++;
            m++;
        }
        return m;
    }

    private static bool IsDoubleConsonant(string s)
        => s.Length >= 2 && s[^1] == s[^2] && IsConsonant(s, s.Length - 1);

    private static bool EndsWithCvc(string s)
    {
        if (s.Length < 3) return false;
        int i = s.Length - 1;
        return IsConsonant(s, i) && !IsConsonant(s, i - 1) && IsConsonant(s, i - 2) &&
               s[i] != 'w' && s[i] != 'x' && s[i] != 'y';
    }

    private static string ApplyStep2(string w)
    {
        if (w.Length < 4) return w;
        foreach (var (suffix, replacement) in _step2Rules)
            if (w.EndsWith(suffix) && MeasureM(w[..^suffix.Length]) > 0)
                return w[..^suffix.Length] + replacement;
        return w;
    }

    private static string ApplyStep3(string w)
    {
        foreach (var (suffix, replacement) in _step3Rules)
            if (w.EndsWith(suffix) && MeasureM(w[..^suffix.Length]) > 0)
                return w[..^suffix.Length] + replacement;
        return w;
    }

    private static string ApplyStep4(string w)
    {
        foreach (var suffix in _step4Suffixes)
        {
            if (!w.EndsWith(suffix)) continue;
            var stem = w[..^suffix.Length];
            if (suffix == "ion" && (stem.EndsWith("s") || stem.EndsWith("t")) && MeasureM(stem) > 1)
                return stem;
            if (suffix != "ion" && MeasureM(stem) > 1) return stem;
        }
        return w;
    }

    private static readonly (string, string)[] _step2Rules =
    {
        ("ational","ate"), ("tional","tion"), ("enci","ence"), ("anci","ance"),
        ("izer","ize"), ("abli","able"), ("alli","al"), ("entli","ent"),
        ("eli","e"), ("ousli","ous"), ("ization","ize"), ("ation","ate"),
        ("ator","ate"), ("alism","al"), ("iveness","ive"), ("fulness","ful"),
        ("ousness","ous"), ("aliti","al"), ("iviti","ive"), ("biliti","ble"),
        ("logi","log"),
    };

    private static readonly (string, string)[] _step3Rules =
    {
        ("icate","ic"), ("ative",""), ("alize","al"), ("iciti","ic"),
        ("ical","ic"), ("ful",""), ("ness",""),
    };

    private static readonly string[] _step4Suffixes =
    {
        "al","ance","ence","er","ic","able","ible","ant","ement","ment","ent",
        "ion","ou","ism","ate","iti","ous","ive","ize",
    };
}

public class RTreeIndex
{
    public string IdColumn = "id";
    public List<string> CoordColumns = new();
    public Dictionary<long, double[]> Entries = new();
    public int NumDimensions => CoordColumns.Count / 2;

    public IEnumerable<long> QueryRange(double[] mins, double[] maxs)
    {
        foreach (var kv in Entries)
        {
            var coords = kv.Value;
            var match = true;
            for (var i = 0; i + 1 < coords.Length; i += 2)
            {
                var entMin = coords[i];
                var entMax = coords[i + 1];
                int d = i / 2;
                if (d < maxs.Length && maxs[d] < entMin) { match = false; break; }
                if (d < mins.Length && mins[d] > entMax) { match = false; break; }
            }
            if (match) yield return kv.Key;
        }
    }
}

public class IndexEntry
{
    public SatsaviDB.Vdbe.Mem[] Keys;
    public long Rowid;
    public IndexEntry(SatsaviDB.Vdbe.Mem[] keys, long rowid) { Keys = keys; Rowid = rowid; }
}

public class IndexInfo
{
    public string Name = "";
    public string TableName = "";
    public int TableRootPage;
    public bool Unique;
    public List<string> Columns = new();
    public List<int> ColumnIndexes = new();
    public List<bool> Descending = new();
    public List<Expr?> ColumnExprs = new();
    public List<IndexEntry> Entries = new();
    public Expr? WhereExpr;

    public int FindFirstGE(SatsaviDB.Vdbe.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Vdbe.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindInsertPos(SatsaviDB.Vdbe.Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            int cmp = CompareKeys(Entries[mid].Keys, keys, nSearch);
            if (cmp < 0 || (cmp == 0 && Entries[mid].Rowid < rowid))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int nCols)
    {
        int an = a.Length, bn = b.Length;
        int n = nCols < an ? nCols : an;
        if (bn < n) n = bn;
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareMemVal(a[i], b[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] CompareKeysBatch(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int nCols)
    {
        int minLen = Math.Min(a.Length, b.Length);
        if (minLen > nCols) minLen = nCols;
        var results = new int[minLen];
        for (int i = 0; i < minLen; i++) results[i] = CompareMemVal(a[i], b[i]);
        return results;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareMemVal(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        var fa = a.Flags;
        var fb = b.Flags;

        bool aNull = (fa & SatsaviDB.Vdbe.MemFlags.Null) != 0;
        bool bNull = (fb & SatsaviDB.Vdbe.MemFlags.Null) != 0;
        if (aNull | bNull)
        {
            if (aNull && bNull) return 0;
            return aNull ? -1 : 1;
        }

        const SatsaviDB.Vdbe.MemFlags numMask = SatsaviDB.Vdbe.MemFlags.Int | SatsaviDB.Vdbe.MemFlags.Real;
        bool aNum = (fa & numMask) != 0;
        bool bNum = (fb & numMask) != 0;

        if (aNum & bNum)
        {
            if ((fa & SatsaviDB.Vdbe.MemFlags.Int) != 0 && (fb & SatsaviDB.Vdbe.MemFlags.Int) != 0)
                return a.I < b.I ? -1 : (a.I > b.I ? 1 : 0);
            return CompareNumeric(a, b);
        }
        if (aNum) return -1;
        if (bNum) return 1;

        bool aStr = (fa & SatsaviDB.Vdbe.MemFlags.Str) != 0;
        bool bStr = (fb & SatsaviDB.Vdbe.MemFlags.Str) != 0;
        if (aStr & bStr) return CompareText(a, b);
        if (aStr) return -1;
        if (bStr) return 1;

        bool aBlob = (fa & SatsaviDB.Vdbe.MemFlags.Blob) != 0;
        bool bBlob = (fb & SatsaviDB.Vdbe.MemFlags.Blob) != 0;
        if (aBlob & bBlob) return CompareBlob(a, b);
        return 0;
    }

    private static int MemTypeOrder(SatsaviDB.Vdbe.Mem m)
    {
        var f = m.Flags;
        if ((f & SatsaviDB.Vdbe.MemFlags.Null) != 0) return 0;
        if ((f & SatsaviDB.Vdbe.MemFlags.Int) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Real) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Str) != 0) return 2;
        if ((f & SatsaviDB.Vdbe.MemFlags.Blob) != 0) return 3;
        return 0;
    }

    private static int CompareNumeric(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        double da = (a.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)a.I : a.R;
        double db = (b.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)b.I : b.R;
        return da.CompareTo(db);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareText(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        int an = a.Z != null ? a.N : 0;
        int bn = b.Z != null ? b.N : 0;
        if (an == 0) return bn == 0 ? 0 : -1;
        if (bn == 0) return 1;
        return a.Z!.AsSpan(0, an).SequenceCompareTo(b.Z!.AsSpan(0, bn));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareBlob(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        int na = a.Z != null ? a.N : 0;
        int nb = b.Z != null ? b.N : 0;
        if (na == 0) return nb == 0 ? 0 : -1;
        if (nb == 0) return 1;
        return a.Z!.AsSpan(0, na).SequenceCompareTo(b.Z!.AsSpan(0, nb));
    }
}

public class DatabaseSchema
{
    private readonly Dictionary<string, TableInfo> _tables =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IndexInfo> _indexes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerInfo> _triggers =
        new(StringComparer.OrdinalIgnoreCase);

    public SatsaviDB.Vdbe.Mem[]? TriggerNewRow { get; set; }
    public SatsaviDB.Vdbe.Mem[]? TriggerOldRow { get; set; }
    public TableInfo? TriggerTableInfo { get; set; }

    public TableInfo? FindTable(string name, string schema = "main")
    {
        if (_tables.TryGetValue(name, out var t)) return t;
        if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
            if (_tables.TryGetValue($"{schema}.{name}", out var t2)) return t2;
        return null;
    }

    public void AddTable(TableInfo t) => _tables[t.Name] = t;

    public void RemoveTable(string name, string schema = "main")
        => _tables.Remove(name);

    public IEnumerable<TableInfo> Tables => _tables.Values;
    public IEnumerable<TableInfo> AllTables() => _tables.Values;

    public void AddTableWithSchema(TableInfo t, string schemaName)
    {
        t.Schema = schemaName;
        _tables[$"{schemaName}.{t.Name}"] = t;
    }

    public void RemoveSchemaPrefix(string schemaName)
    {
        string prefix = schemaName + ".";
        var keys = new List<string>();
        foreach (var k in _tables.Keys)
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) keys.Add(k);
        foreach (var k in keys) _tables.Remove(k);
    }

    public void AddIndex(IndexInfo idx) => _indexes[idx.Name] = idx;

    public IndexInfo? FindIndex(string name)
        => _indexes.TryGetValue(name, out var idx) ? idx : null;

    public void DropIndex(string name) => _indexes.Remove(name);

    public IEnumerable<IndexInfo> IndexesForTable(string tableName)
    {
        foreach (var idx in _indexes.Values)
            if (string.Equals(idx.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                yield return idx;
    }

    public void AddTrigger(TriggerInfo trig) => _triggers[trig.Name] = trig;

    public bool TriggerExists(string name, string schema = "main")
        => _triggers.ContainsKey(name);

    public void DropTrigger(string name, string schema = "main")
        => _triggers.Remove(name);

    public IEnumerable<TriggerInfo> TriggersForTable(string table, TriggerEvent evt, TriggerTiming timing,
        IEnumerable<string>? updatedCols = null)
    {
        var updatedColSet = updatedCols != null
            ? new System.Collections.Generic.HashSet<string>(updatedCols, StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var tr in _triggers.Values)
        {
            if (!string.Equals(tr.Table, table, StringComparison.OrdinalIgnoreCase)) continue;
            if (tr.Event != evt || tr.Timing != timing) continue;
            if (evt == TriggerEvent.Update && tr.UpdateCols != null && tr.UpdateCols.Count > 0
                && updatedColSet != null
                && !tr.UpdateCols.Any(c => updatedColSet.Contains(c)))
                continue;
            yield return tr;
        }
    }
}

public class TriggerInfo
{
    public string Name = "";
    public string Schema = "main";
    public TriggerTiming Timing;
    public TriggerEvent Event;
    public string Table = "";
    public Expr? When;
    public List<Statement> Body = new();
    public List<string>? UpdateCols;
}

