namespace SatsaviDB.Compiler;

public class FtsIndex
{
    public List<string> ContentColumns = new();
    public Dictionary<string, SortedSet<long>> Inverted =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, string[]> Docs = new();
    public Dictionary<long, int> DocLengths = new();
    public double AvgDocLength;
    private int _totalDocLength;
    public long MaxRowid;

    private List<(string term, long doc, long cnt)>? _sortedVocabCache;
    private int _vocabCacheVersion = -1;

    public List<(string term, long doc, long cnt)> GetSortedVocab()
    {
        if (_sortedVocabCache != null && _vocabCacheVersion == Inverted.Count)
            return _sortedVocabCache;
        var list = new List<(string term, long doc, long cnt)>(Inverted.Count);
        foreach (var kv in Inverted)
            list.Add((kv.Key, (long)kv.Value.Count, (long)kv.Value.Count));
        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.term, b.term));
        _sortedVocabCache = list;
        _vocabCacheVersion = Inverted.Count;
        return list;
    }

    public void Index(long rowid, string[] vals)
    {
        Docs[rowid] = vals;
        if (rowid > MaxRowid) MaxRowid = rowid;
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
        if (DocLengths.TryGetValue(rowid, out var prevLen))
            _totalDocLength -= prevLen;
        DocLengths[rowid] = tokCount;
        _totalDocLength += tokCount;
        AvgDocLength = DocLengths.Count == 0 ? 0 : (double)_totalDocLength / DocLengths.Count;
    }

    public void Remove(long rowid)
    {
        if (!Docs.TryGetValue(rowid, out var vals)) return;
        Docs.Remove(rowid);
        if (DocLengths.TryGetValue(rowid, out var prevLen))
        {
            _totalDocLength -= prevLen;
            DocLengths.Remove(rowid);
        }
        foreach (var val in vals)
        {
            if (val == null) continue;
            foreach (var token in Tokenize(val))
            {
                if (Inverted.TryGetValue(token, out var set))
                    set.Remove(rowid);
            }
        }
        AvgDocLength = DocLengths.Count == 0 ? 0 : (double)_totalDocLength / DocLengths.Count;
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
            var toksSet = new HashSet<string>(MatchingTokens(term), StringComparer.OrdinalIgnoreCase);
            int tf = 0;
            if (Docs.TryGetValue(rowid, out var vals))
            {
                foreach (var val in vals)
                    if (val != null)
                        foreach (var t in Tokenize(val))
                            if (toksSet.Contains(t)) tf++;
            }
            int df = 0;
            foreach (var tok in toksSet)
                if (Inverted.TryGetValue(tok, out var s)) df += s.Count;
            if (df == 0 || tf == 0) continue;
            double idf = Math.Log((N - df + 0.5) / (df + 0.5) + 1.0);
            double normTf = tf * (k1 + 1) / (tf + k1 * (1 - b + b * docLen / Math.Max(1, AvgDocLength)));
            score += idf * normTf;
        }
        return -score;
    }

    public List<(int col, int start, int end)> FindMatchPositions(long rowid, IEnumerable<string> queryTerms)
    {
        var result = new List<(int col, int start, int end)>(16);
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
                    var _tlen = i - start;
                    var tok = string.Create(_tlen, (val, start), static (span, s) =>
                    {
                        for (int j = 0; j < span.Length; j++)
                            span[j] = char.ToLowerInvariant(s.val[s.start + j]);
                    });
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
        if (term.EndsWith("*", StringComparison.Ordinal))
        {
            var prefix = PorterStem(term[..^1].ToLowerInvariant());
            return Inverted.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        var stemmed = PorterStem(term.ToLowerInvariant());
        return Inverted.ContainsKey(stemmed) ? new[] { stemmed } : Array.Empty<string>();
    }

    private HashSet<long> EvalQuery(QueryNode node)
    {
        switch (node.Kind)
        {
            case QueryNodeKind.Term:
                {
                    var result = new HashSet<long>();
                    foreach (var tok in MatchingTokens(node.Term!))
                        if (Inverted.TryGetValue(tok, out var set))
                            result.UnionWith(set);
                    return result;
                }
            case QueryNodeKind.Phrase:
                return EvalPhrase(node.PhraseTerms!);
            case QueryNodeKind.And:
                {
                    var left = EvalQuery(node.Left!);
                    left.IntersectWith(EvalQuery(node.Right!));
                    return left;
                }
            case QueryNodeKind.Or:
                {
                    var left = EvalQuery(node.Left!);
                    left.UnionWith(EvalQuery(node.Right!));
                    return left;
                }
            case QueryNodeKind.Not:
                {
                    var all = new HashSet<long>(Docs.Keys);
                    all.ExceptWith(EvalQuery(node.Right!));
                    var left = EvalQuery(node.Left!);
                    left.IntersectWith(all);
                    return left;
                }
            default:
                return new HashSet<long>();
        }
    }

    private HashSet<long> EvalPhrase(List<string> terms)
    {
        HashSet<long>? candidates = null;
        foreach (var t in terms)
        {
            var stemmed = PorterStem(t.ToLowerInvariant());
            if (!Inverted.TryGetValue(stemmed, out var set))
                return new HashSet<long>();
            if (candidates == null)
                candidates = new HashSet<long>(set);
            else
                candidates.IntersectWith(set);
        }
        if (candidates == null || candidates.Count == 0)
            return new HashSet<long>();

        var stemmedPhraseTerms = new List<string>(terms.Count);
        for (int t = 0; t < terms.Count; t++)
            stemmedPhraseTerms.Add(PorterStem(terms[t].ToLowerInvariant()));

        var result = new HashSet<long>();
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
                    if (match) { result.Add(rowid); goto nextDoc; }
                }
            }
        nextDoc:;
        }
        return result;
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
        if (toks[pos].StartsWith("\"", StringComparison.Ordinal))
        {
            var phrase = toks[pos].Trim('"');
            pos++;
            var phraseTerms = new List<string>();
            foreach (var pt in Tokenize(phrase)) phraseTerms.Add(PorterStem(pt));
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
                var _tlen2 = i - start;
                yield return PorterStem(string.Create(_tlen2, (text, start), static (span, s) =>
                {
                    for (int j = 0; j < span.Length; j++)
                        span[j] = char.ToLowerInvariant(s.text[s.start + j]);
                }));
                start = -1;
            }
        }
    }

    public static string PorterStem(string word)
    {
        if (word.Length <= 2) return word;
        if (word.EndsWith("sses", StringComparison.Ordinal)) word = word[..^2];
        else if (word.EndsWith("ies", StringComparison.Ordinal)) word = word[..^2];
        else if (word.EndsWith("ss", StringComparison.Ordinal)) { }
        else if (word.EndsWith("s", StringComparison.Ordinal) && word.Length > 2) word = word[..^1];
        bool step1bDone = false;
        if (word.EndsWith("eed", StringComparison.Ordinal) && MeasureM(word[..^3]) > 0) { word = word[..^1]; }
        else if (word.EndsWith("ed", StringComparison.Ordinal) && ContainsVowel(word[..^2]))
        { word = word[..^2]; step1bDone = true; }
        else if (word.EndsWith("ing", StringComparison.Ordinal) && ContainsVowel(word[..^3]))
        { word = word[..^3]; step1bDone = true; }
        if (step1bDone)
        {
            if (word.EndsWith("at", StringComparison.Ordinal) || word.EndsWith("bl", StringComparison.Ordinal) || word.EndsWith("iz", StringComparison.Ordinal)) word += "e";
            else if (word.Length > 1 && IsDoubleConsonant(word) &&
                     !word.EndsWith("l", StringComparison.Ordinal) && !word.EndsWith("s", StringComparison.Ordinal) && !word.EndsWith("z", StringComparison.Ordinal))
                word = word[..^1];
            else if (MeasureM(word) == 1 && EndsWithCvc(word)) word += "e";
        }
        if (word.EndsWith("y", StringComparison.Ordinal) && ContainsVowel(word[..^1])) word = word[..^1] + "i";
        word = ApplyStep2(word);
        word = ApplyStep3(word);
        word = ApplyStep4(word);
        if (word.EndsWith("e", StringComparison.Ordinal))
        {
            var stem = word[..^1];
            if (MeasureM(stem) > 1) word = stem;
            else if (MeasureM(stem) == 1 && !EndsWithCvc(stem)) word = stem;
        }
        if (MeasureM(word) > 1 && IsDoubleConsonant(word) && word.EndsWith("l", StringComparison.Ordinal))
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
            if (w.EndsWith(suffix, StringComparison.Ordinal) && MeasureM(w[..^suffix.Length]) > 0)
                return w[..^suffix.Length] + replacement;
        return w;
    }

    private static string ApplyStep3(string w)
    {
        foreach (var (suffix, replacement) in _step3Rules)
            if (w.EndsWith(suffix, StringComparison.Ordinal) && MeasureM(w[..^suffix.Length]) > 0)
                return w[..^suffix.Length] + replacement;
        return w;
    }

    private static string ApplyStep4(string w)
    {
        foreach (var suffix in _step4Suffixes)
        {
            if (!w.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var stem = w[..^suffix.Length];
            if (suffix == "ion" && (stem.EndsWith("s", StringComparison.Ordinal) || stem.EndsWith("t", StringComparison.Ordinal)) && MeasureM(stem) > 1)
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
