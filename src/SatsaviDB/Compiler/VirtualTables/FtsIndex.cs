namespace SatsaviDB.Compiler;

internal readonly record struct FtsPhraseInstance(int Phrase, int Column, int Token, int Length);

internal readonly record struct FtsToken(int Start, int End, string Stem);

internal class FtsIndex
{
    public List<string> ContentColumns = new();
    public string? ContentTable;
    public Dictionary<string, SortedSet<long>> Inverted =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, string[]> Docs = new();
    private readonly Dictionary<long, string[][]> _docTokens = new();
    private readonly Dictionary<long, Dictionary<string, int>> _docTermFrequencies = new();
    public Dictionary<long, int> DocLengths = new();
    public double AvgDocLength;
    private int _totalDocLength;
    public long MaxRowid;

    private List<(string term, long doc, long cnt)>? _sortedVocabCache;
    private int _vocabCacheVersion = -1;
    private readonly Dictionary<string, string[]> _matchingTokenCache =
        new(StringComparer.OrdinalIgnoreCase);
    private int _matchingTokenCacheVersion = -1;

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
        Remove(rowid);

        Docs[rowid] = vals;
        if (rowid > MaxRowid) MaxRowid = rowid;
        var tokenizedCols = new string[vals.Length][];
        var termFrequencies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int tokCount = 0;
        for (int i = 0; i < vals.Length; i++)
        {
            var val = vals[i];
            if (val == null) continue;
            var tokens = TokenizeToArray(val);
            tokenizedCols[i] = tokens;
            foreach (var token in tokens)
            {
                if (!Inverted.TryGetValue(token, out var set))
                    Inverted[token] = set = new SortedSet<long>();
                set.Add(rowid);
                termFrequencies[token] = termFrequencies.TryGetValue(token, out var freq) ? freq + 1 : 1;
                tokCount++;
            }
        }
        _docTokens[rowid] = tokenizedCols;
        _docTermFrequencies[rowid] = termFrequencies;
        DocLengths[rowid] = tokCount;
        _totalDocLength += tokCount;
        AvgDocLength = DocLengths.Count == 0 ? 0 : (double)_totalDocLength / DocLengths.Count;
        InvalidateCaches();
    }

    public void Remove(long rowid)
    {
        if (!Docs.TryGetValue(rowid, out var vals)) return;
        Docs.Remove(rowid);
        _docTermFrequencies.Remove(rowid);
        if (DocLengths.TryGetValue(rowid, out var prevLen))
        {
            _totalDocLength -= prevLen;
            DocLengths.Remove(rowid);
        }
        if (_docTokens.TryGetValue(rowid, out var tokenizedVals))
        {
            foreach (var tokens in tokenizedVals)
            {
                if (tokens == null) continue;
                foreach (var token in tokens)
                {
                    if (Inverted.TryGetValue(token, out var set))
                    {
                        set.Remove(rowid);
                        if (set.Count == 0)
                            Inverted.Remove(token);
                    }
                }
            }
        }
        else
        {
            foreach (var val in vals)
            {
                if (val == null) continue;
                foreach (var token in Tokenize(val))
                {
                    if (Inverted.TryGetValue(token, out var set))
                    {
                        set.Remove(rowid);
                        if (set.Count == 0)
                            Inverted.Remove(token);
                    }
                }
            }
        }
        _docTokens.Remove(rowid);
        AvgDocLength = DocLengths.Count == 0 ? 0 : (double)_totalDocLength / DocLengths.Count;
        InvalidateCaches();
    }

    public HashSet<long> Match(string query)
    {
        var parsed = ParseQuery(query);
        if (parsed == null) return new HashSet<long>();
        return EvalQuery(parsed);
    }

    public double Bm25Score(long rowid, IEnumerable<string> queryTerms, double k1 = 1.2, double b = 0.75)
    {
        double score = 0.0;
        int docLen = DocLengths.TryGetValue(rowid, out var dl) ? dl : 0;
        int N = Docs.Count;
        if (N == 0) return 0.0;
        if (!_docTermFrequencies.TryGetValue(rowid, out var termFrequencies))
            return 0.0;
        foreach (var term in queryTerms)
        {
            var matchingTokens = MatchingTokens(term);
            int tf = 0;
            int df = 0;
            foreach (var tok in matchingTokens)
            {
                if (termFrequencies.TryGetValue(tok, out var termCount))
                    tf += termCount;
                if (Inverted.TryGetValue(tok, out var s)) df += s.Count;
            }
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

    public List<FtsPhraseInstance> FindPhraseInstances(long rowid, string query)
    {
        var instances = new List<FtsPhraseInstance>();
        if (!Docs.TryGetValue(rowid, out var values))
            return instances;
        var phrases = new List<(string[] Terms, bool Stemmed, HashSet<int>? Columns)>();
        CollectPhrases(ParseQuery(query), phrases);
        for (int column = 1; column < values.Length; column++)
        {
            var tokens = TokenizeWithOffsets(values[column]);
            for (int phrase = 0; phrase < phrases.Count; phrase++)
            {
                var (terms, stemmed, columns) = phrases[phrase];
                if (terms.Length == 0 || (columns != null && !columns.Contains(column)))
                    continue;
                for (int start = 0; start + terms.Length <= tokens.Count; start++)
                {
                    bool matched = true;
                    for (int k = 0; k < terms.Length && matched; k++)
                        matched = TokenMatchesTerm(tokens[start + k].Stem, terms[k], stemmed);
                    if (matched)
                        instances.Add(new FtsPhraseInstance(phrase, column, start, terms.Length));
                }
            }
        }

        instances.Sort(static (a, b) => a.Column != b.Column ? a.Column.CompareTo(b.Column) : a.Token.CompareTo(b.Token));
        return instances;
    }

    public static List<FtsToken> TokenizeWithOffsets(string? text)
    {
        var tokens = new List<FtsToken>();
        if (string.IsNullOrEmpty(text))
            return tokens;
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool isWordChar = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
            if (isWordChar && start < 0)
            {
                start = i;
            }
            else if (!isWordChar && start >= 0)
            {
                tokens.Add(new FtsToken(start, i, PorterStem(text[start..i].ToLowerInvariant())));
                start = -1;
            }
        }

        return tokens;
    }

    private static bool TokenMatchesTerm(string stem, string term, bool stemmed)
    {
        if (stemmed)
            return string.Equals(stem, term, StringComparison.Ordinal);
        if (term.EndsWith("*", StringComparison.Ordinal))
            return stem.StartsWith(PorterStem(term[..^1].ToLowerInvariant()), StringComparison.Ordinal);
        return string.Equals(stem, PorterStem(term.ToLowerInvariant()), StringComparison.Ordinal);
    }

    private static void CollectPhrases(QueryNode? node, List<(string[] Terms, bool Stemmed, HashSet<int>? Columns)> phrases)
    {
        if (node == null)
            return;
        if (node.Kind == QueryNodeKind.Term)
        {
            phrases.Add((new[] { node.Term! }, false, node.Columns));
            return;
        }
        if (node.Kind == QueryNodeKind.Phrase)
        {
            phrases.Add((node.PhraseTerms!.ToArray(), true, node.Columns));
            return;
        }
        CollectPhrases(node.Left, phrases);
        if (node.Kind != QueryNodeKind.Not)
            CollectPhrases(node.Right, phrases);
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
        if (node.Kind != QueryNodeKind.Not)
            CollectTerms(node.Right, terms);
    }

    private IReadOnlyList<string> MatchingTokens(string term)
    {
        if (_matchingTokenCacheVersion != Inverted.Count)
        {
            _matchingTokenCache.Clear();
            _matchingTokenCacheVersion = Inverted.Count;
        }
        if (_matchingTokenCache.TryGetValue(term, out var cached))
            return cached;

        string[] result;
        if (term.EndsWith("*", StringComparison.Ordinal))
        {
            var prefix = PorterStem(term[..^1].ToLowerInvariant());
            var matches = new List<string>();
            foreach (var k in Inverted.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    matches.Add(k);
            result = matches.ToArray();
        }
        else
        {
            var stemmed = PorterStem(term.ToLowerInvariant());
            result = Inverted.ContainsKey(stemmed) ? new[] { stemmed } : Array.Empty<string>();
        }
        _matchingTokenCache[term] = result;
        return result;
    }

    private HashSet<long> EvalQuery(QueryNode node)
    {
        switch (node.Kind)
        {
            case QueryNodeKind.Term:
                {
                    var result = new HashSet<long>();
                    foreach (var tok in MatchingTokens(node.Term!))
                    {
                        if (!Inverted.TryGetValue(tok, out var set))
                            continue;
                        if (node.Columns == null)
                        {
                            result.UnionWith(set);
                            continue;
                        }

                        foreach (long rowid in set)
                        {
                            if (DocumentHasTokenInColumns(rowid, tok, node.Columns))
                                result.Add(rowid);
                        }
                    }
                    return result;
                }
            case QueryNodeKind.Phrase:
                return EvalPhrase(node.PhraseTerms!, node.Columns);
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
                    var left = node.Left == null ? new HashSet<long>(Docs.Keys) : EvalQuery(node.Left);
                    if (node.Right != null)
                        left.ExceptWith(EvalQuery(node.Right));
                    return left;
                }
            default:
                return new HashSet<long>();
        }
    }

    private bool DocumentHasTokenInColumns(long rowid, string token, HashSet<int> columns)
    {
        if (!_docTokens.TryGetValue(rowid, out var tokenizedVals))
            return false;
        foreach (int column in columns)
        {
            if (column >= tokenizedVals.Length || tokenizedVals[column] == null)
                continue;
            foreach (string candidate in tokenizedVals[column])
            {
                if (string.Equals(candidate, token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private HashSet<long> EvalPhrase(List<string> terms, HashSet<int>? columns)
    {
        var phraseTerms = new List<string>(terms.Count);
        HashSet<long>? candidates = null;
        foreach (var t in terms)
        {
            var normalized = t.ToLowerInvariant();
            phraseTerms.Add(normalized);
            if (!Inverted.TryGetValue(normalized, out var set))
                return new HashSet<long>();
            if (candidates == null)
                candidates = new HashSet<long>(set);
            else
                candidates.IntersectWith(set);
        }
        if (candidates == null || candidates.Count == 0)
            return new HashSet<long>();

        var result = new HashSet<long>();
        foreach (var rowid in candidates)
        {
            if (!_docTokens.TryGetValue(rowid, out var tokenizedVals)) continue;
            for (int column = 0; column < tokenizedVals.Length; column++)
            {
                var tokens = tokenizedVals[column];
                if (tokens == null || tokens.Length == 0 || (columns != null && !columns.Contains(column))) continue;
                for (int i = 0; i <= tokens.Length - phraseTerms.Count; i++)
                {
                    bool match = true;
                    for (int j = 0; j < phraseTerms.Count; j++)
                        if (!string.Equals(tokens[i + j], phraseTerms[j], StringComparison.OrdinalIgnoreCase))
                        { match = false; break; }
                    if (match) { result.Add(rowid); goto nextDoc; }
                }
            }
        nextDoc:;
        }
        return result;
    }

    private void InvalidateCaches()
    {
        _sortedVocabCache = null;
        _vocabCacheVersion = -1;
        _matchingTokenCache.Clear();
        _matchingTokenCacheVersion = -1;
    }

    private static string[] TokenizeToArray(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();

        var tokens = new List<string>();
        foreach (var token in Tokenize(text))
            tokens.Add(token);
        return tokens.ToArray();
    }

    private enum QueryNodeKind { Term, Phrase, And, Or, Not }
    private class QueryNode
    {
        public QueryNodeKind Kind;
        public string? Term;
        public List<string>? PhraseTerms;
        public QueryNode? Left, Right;
        public HashSet<int>? Columns;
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
        var left = ParseExclusion(null, toks, ref pos);
        while (pos < toks.Count &&
               !string.Equals(toks[pos], "OR", StringComparison.OrdinalIgnoreCase) &&
               toks[pos] != ")")
        {
            if (toks[pos] == "-" && !IsColumnFilterAt(toks, pos + 1))
            {
                left = ParseExclusion(left, toks, ref pos);
                continue;
            }
            if (string.Equals(toks[pos], "AND", StringComparison.OrdinalIgnoreCase)) pos++;
            var right = ParseNot(toks, ref pos);
            if (right == null) break;
            left = left == null ? right : new QueryNode { Kind = QueryNodeKind.And, Left = left, Right = right };
        }
        return left;
    }

    private QueryNode? ParseExclusion(QueryNode? left, List<string> toks, ref int pos)
    {
        if (pos >= toks.Count || toks[pos] != "-" || IsColumnFilterAt(toks, pos + 1))
            return left ?? ParseNot(toks, ref pos);
        pos++;
        var excluded = ParseAtom(toks, ref pos);
        return new QueryNode { Kind = QueryNodeKind.Not, Left = left, Right = excluded };
    }

    private QueryNode? ParseNot(List<string> toks, ref int pos)
    {
        if (pos < toks.Count && string.Equals(toks[pos], "NOT", StringComparison.OrdinalIgnoreCase))
            throw new SatsaviException("fts5: syntax error near \"NOT\"");

        var left = ParseAtom(toks, ref pos);
        while (pos < toks.Count && string.Equals(toks[pos], "NOT", StringComparison.OrdinalIgnoreCase))
        {
            pos++;
            var right = ParseAtom(toks, ref pos);
            left = new QueryNode { Kind = QueryNodeKind.Not, Left = left, Right = right };
        }
        return left;
    }

    private QueryNode? ParseAtom(List<string> toks, ref int pos)
    {
        if (pos >= toks.Count) return null;
        if (TryParseColumnFilter(toks, ref pos, out var columns))
        {
            var filtered = ParseAtom(toks, ref pos);
            RestrictToColumns(filtered, columns);
            return filtered;
        }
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
            foreach (var pt in Tokenize(phrase)) phraseTerms.Add(pt);
            return new QueryNode { Kind = QueryNodeKind.Phrase, PhraseTerms = phraseTerms };
        }
        var t = toks[pos++];
        return new QueryNode { Kind = QueryNodeKind.Term, Term = t };
    }

    private static bool IsColumnFilterAt(List<string> toks, int pos)
    {
        if (pos >= toks.Count)
            return false;
        if (toks[pos] == "{")
            return true;
        return pos + 1 < toks.Count && toks[pos + 1] == ":" && IsBareword(toks[pos]);
    }

    private static bool IsBareword(string token)
        => token.Length > 0 && token[0] != '"' && token is not ("(" or ")" or "-" or ":" or "{" or "}");

    private bool TryParseColumnFilter(List<string> toks, ref int pos, out HashSet<int> columns)
    {
        columns = new HashSet<int>();
        bool negated = toks[pos] == "-";
        int start = negated ? pos + 1 : pos;
        if (!IsColumnFilterAt(toks, start))
            return false;

        var names = new List<string>();
        int next = start;
        if (toks[next] == "{")
        {
            next++;
            while (next < toks.Count && toks[next] != "}")
                names.Add(toks[next++]);
            next++;
        }
        else
        {
            names.Add(toks[next++]);
        }

        if (next >= toks.Count || toks[next] != ":")
            throw new SatsaviException("fts5: syntax error near \"" + (next < toks.Count ? toks[next] : "") + "\"");
        pos = next + 1;

        var named = new HashSet<int>();
        foreach (string name in names)
        {
            int index = ContentColumns.FindIndex(column => string.Equals(column, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new SatsaviException($"no such column: {name}");
            named.Add(index + 1);
        }

        if (!negated)
        {
            columns = named;
            return true;
        }

        for (int column = 1; column <= ContentColumns.Count; column++)
        {
            if (!named.Contains(column))
                columns.Add(column);
        }

        return true;
    }

    private static void RestrictToColumns(QueryNode? node, HashSet<int> columns)
    {
        if (node == null)
            return;
        if (node.Kind is QueryNodeKind.Term or QueryNodeKind.Phrase)
        {
            if (node.Columns == null)
                node.Columns = new HashSet<int>(columns);
            else
                node.Columns.IntersectWith(columns);
            return;
        }

        RestrictToColumns(node.Left, columns);
        RestrictToColumns(node.Right, columns);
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
            if (query[i] is '(' or ')' or '-' or ':' or '{' or '}')
            {
                result.Add(query[i].ToString());
                i++;
                continue;
            }
            int start = i;
            while (i < query.Length && !char.IsWhiteSpace(query[i]) &&
                   query[i] is not ('(' or ')' or ':' or '{' or '}' or '"'))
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
        Span<char> buf = word.Length + 2 <= 80
            ? stackalloc char[word.Length + 2]
            : new char[word.Length + 2];
        word.AsSpan().CopyTo(buf);
        int wlen = word.Length;

        if (SpanEndsWith(buf, wlen, "sses")) wlen -= 2;
        else if (SpanEndsWith(buf, wlen, "ies")) wlen -= 2;
        else if (!SpanEndsWith(buf, wlen, "ss") && SpanEndsWith(buf, wlen, "s") && wlen > 2) wlen--;

        bool step1bDone = false;
        if (SpanEndsWith(buf, wlen, "eed") && MeasureM(buf[..(wlen - 3)]) > 0)
        { wlen--; }
        else if (SpanEndsWith(buf, wlen, "ed") && ContainsVowel(buf[..(wlen - 2)]))
        { wlen -= 2; step1bDone = true; }
        else if (SpanEndsWith(buf, wlen, "ing") && ContainsVowel(buf[..(wlen - 3)]))
        { wlen -= 3; step1bDone = true; }

        if (step1bDone)
        {
            if (SpanEndsWith(buf, wlen, "at") || SpanEndsWith(buf, wlen, "bl") || SpanEndsWith(buf, wlen, "iz"))
                buf[wlen++] = 'e';
            else if (wlen > 1 && IsDoubleConsonant(buf[..wlen]) &&
                     !SpanEndsWith(buf, wlen, "l") && !SpanEndsWith(buf, wlen, "s") && !SpanEndsWith(buf, wlen, "z"))
                wlen--;
            else if (MeasureM(buf[..wlen]) == 1 && EndsWithCvc(buf[..wlen]))
                buf[wlen++] = 'e';
        }

        if (SpanEndsWith(buf, wlen, "y") && ContainsVowel(buf[..(wlen - 1)]))
            buf[wlen - 1] = 'i';

        wlen = ApplyStepRulesSpan(buf, wlen, _step2Rules, minM: 0);
        wlen = ApplyStepRulesSpan(buf, wlen, _step3Rules, minM: 0);
        wlen = ApplyStep4Span(buf, wlen);

        if (SpanEndsWith(buf, wlen, "e"))
        {
            int stemLen = wlen - 1;
            int m = MeasureM(buf[..stemLen]);
            if (m > 1 || (m == 1 && !EndsWithCvc(buf[..stemLen])))
                wlen = stemLen;
        }

        if (MeasureM(buf[..wlen]) > 1 && IsDoubleConsonant(buf[..wlen]) && buf[wlen - 1] == 'l')
            wlen--;

        var result = buf[..wlen];
        return result.SequenceEqual(word.AsSpan()) ? word : new string(result);
    }

    private static bool SpanEndsWith(Span<char> buf, int len, string suffix)
        => len >= suffix.Length && buf[(len - suffix.Length)..len].SequenceEqual(suffix.AsSpan());

    private static int ApplyStepRulesSpan(Span<char> buf, int wlen, (string suffix, string replacement)[] rules, int minM)
    {
        if (wlen < 4) return wlen;
        foreach (var (suffix, replacement) in rules)
        {
            if (!SpanEndsWith(buf, wlen, suffix)) continue;
            int stemLen = wlen - suffix.Length;
            if (MeasureM(buf[..stemLen]) > minM)
            {
                replacement.AsSpan().CopyTo(buf[stemLen..]);
                return stemLen + replacement.Length;
            }
        }
        return wlen;
    }

    private static int ApplyStep4Span(Span<char> buf, int wlen)
    {
        foreach (var suffix in _step4Suffixes)
        {
            if (!SpanEndsWith(buf, wlen, suffix)) continue;
            int stemLen = wlen - suffix.Length;
            if (suffix == "ion")
            {
                if (stemLen > 0 && (buf[stemLen - 1] == 's' || buf[stemLen - 1] == 't') &&
                    MeasureM(buf[..stemLen]) > 1)
                    return stemLen;
            }
            else if (MeasureM(buf[..stemLen]) > 1)
                return stemLen;
        }
        return wlen;
    }

    private static bool IsVowel(char c) => c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u';

    private static bool ContainsVowel(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (i == 0 ? IsVowel(c) : (IsVowel(c) || (c == 'y' && !IsVowel(s[i - 1]))))
                return true;
        }
        return false;
    }

    private static bool IsConsonant(ReadOnlySpan<char> s, int i)
    {
        char c = s[i];
        if (IsVowel(c)) return false;
        if (c == 'y') return i == 0 || !IsConsonant(s, i - 1);
        return true;
    }

    private static int MeasureM(ReadOnlySpan<char> s)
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

    private static bool IsDoubleConsonant(ReadOnlySpan<char> s)
        => s.Length >= 2 && s[^1] == s[^2] && IsConsonant(s, s.Length - 1);

    private static bool EndsWithCvc(ReadOnlySpan<char> s)
    {
        if (s.Length < 3) return false;
        int i = s.Length - 1;
        return IsConsonant(s, i) && !IsConsonant(s, i - 1) && IsConsonant(s, i - 2) &&
               s[i] != 'w' && s[i] != 'x' && s[i] != 'y';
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
