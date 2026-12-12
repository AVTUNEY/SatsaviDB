using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal readonly record struct FtsPhraseInstance(int Phrase, int Column, int Token, int Length);

internal sealed class FtsIndex
{
    private const int ColumnShift = 32;
    private const double TermSaturation = 1.2;
    private const double LengthNormalization = 0.75;
    private const double LeastFrequencyWeight = 1e-6;

    public List<string> ContentColumns = new();
    public HashSet<int> UnindexedColumns = new();
    public string? ContentTable;
    public FtsTokenizer Tokenizer = FtsTokenizer.Default;
    public Dictionary<long, string?[]> Docs = new();
    public Dictionary<long, int> DocLengths = new();

    private readonly Dictionary<string, Dictionary<long, List<long>>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<long, byte[]> _records = new();
    private readonly SortedSet<long> _rowids = new();
    private readonly Dictionary<long, HashSet<string>> _termsOfDocument = new();
    private long _totalTokens;
    private string[]? _sortedTerms;
    private FtsQuery? _lastQuery;
    private double[]? _lastQueryWeights;

    public long MaxRowid => _rowids.Count == 0 ? 0 : _rowids.Max;

    public long[] Rowids() => _rowids.ToArray();

    public List<(string term, long doc, long cnt)> GetSortedVocab()
    {
        var rows = new List<(string term, long doc, long cnt)>(_postings.Count);
        foreach (string term in SortedTerms())
        {
            long count = 0;
            foreach (List<long> positions in _postings[term].Values)
                count += positions.Count;
            rows.Add((term, _postings[term].Count, count));
        }
        return rows;
    }

    public void Index(long rowid, string?[] values, byte[]? record = null)
    {
        Remove(rowid);
        Docs[rowid] = values;
        if (record != null)
            _records[rowid] = record;
        _rowids.Add(rowid);
        var terms = new HashSet<string>(StringComparer.Ordinal);
        int length = 0;
        for (int column = 0; column < values.Length; column++)
        {
            if (values[column] == null || UnindexedColumns.Contains(column))
                continue;
            List<FtsToken> tokens = Tokenizer.Tokenize(values[column]);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!_postings.TryGetValue(tokens[i].Text, out Dictionary<long, List<long>>? documents))
                    _postings[tokens[i].Text] = documents = new Dictionary<long, List<long>>();
                if (!documents.TryGetValue(rowid, out List<long>? positions))
                    documents[rowid] = positions = new List<long>();
                positions.Add(((long)column << ColumnShift) | (uint)i);
                terms.Add(tokens[i].Text);
            }
            length += tokens.Count;
        }

        _termsOfDocument[rowid] = terms;
        DocLengths[rowid] = length;
        _totalTokens += length;
        ForgetDerivedState();
    }

    public void Remove(long rowid)
    {
        if (!Docs.Remove(rowid))
            return;
        foreach (string term in _termsOfDocument[rowid])
        {
            Dictionary<long, List<long>> documents = _postings[term];
            documents.Remove(rowid);
            if (documents.Count == 0)
                _postings.Remove(term);
        }

        _termsOfDocument.Remove(rowid);
        _records.Remove(rowid);
        _rowids.Remove(rowid);
        _totalTokens -= DocLengths[rowid];
        DocLengths.Remove(rowid);
        ForgetDerivedState();
    }

    internal bool TryGetRecord(long rowid, out byte[]? record) => _records.TryGetValue(rowid, out record);

    private void ForgetDerivedState()
    {
        _sortedTerms = null;
        _lastQueryWeights = null;
    }

    private FtsQuery Parse(string query)
    {
        if (_lastQuery?.Text != query)
        {
            _lastQuery = FtsQueryParser.Parse(query, Tokenizer, ContentColumns);
            _lastQueryWeights = null;
        }
        return _lastQuery;
    }

    public FtsMatches Match(string query)
    {
        long[] rowids = Rows(Parse(query).Root).ToArray();
        Array.Sort(rowids);
        return new FtsMatches(rowids);
    }

    private HashSet<long> Rows(FtsNode node)
    {
        switch (node.Kind)
        {
            case FtsNodeKind.Phrases:
                return RowsWithPhrases(node);
            case FtsNodeKind.And:
            {
                HashSet<long> rows = Rows(node.Children[0]);
                for (int i = 1; i < node.Children.Count && rows.Count > 0; i++)
                    rows.IntersectWith(Rows(node.Children[i]));
                return rows;
            }
            case FtsNodeKind.Or:
            {
                HashSet<long> rows = Rows(node.Children[0]);
                for (int i = 1; i < node.Children.Count; i++)
                    rows.UnionWith(Rows(node.Children[i]));
                return rows;
            }
            case FtsNodeKind.Not:
            {
                HashSet<long> rows = Rows(node.Children[0]);
                rows.ExceptWith(Rows(node.Children[1]));
                return rows;
            }
            default:
                return new HashSet<long>();
        }
    }

    private HashSet<long> RowsWithPhrases(FtsNode node)
    {
        HashSet<long>? candidates = null;
        foreach (FtsPhrase phrase in node.Phrases)
        {
            foreach (FtsTerm term in phrase.Terms)
            {
                HashSet<long> rows = RowsWithTerm(term);
                if (candidates == null)
                    candidates = rows;
                else
                    candidates.IntersectWith(rows);
                if (candidates.Count == 0)
                    return candidates;
            }
        }

        candidates!.RemoveWhere(rowid => PhrasePositions(node, rowid) == null);
        return candidates;
    }

    private HashSet<long> RowsWithTerm(FtsTerm term)
    {
        var rows = new HashSet<long>();
        foreach (string text in IndexedTerms(term))
            rows.UnionWith(_postings[text].Keys);
        return rows;
    }

    private string[] SortedTerms()
    {
        if (_sortedTerms == null)
        {
            _sortedTerms = _postings.Keys.ToArray();
            Array.Sort(_sortedTerms, CompareUtf8);
        }
        return _sortedTerms;
    }

    private static int CompareUtf8(string left, string right)
    {
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            if (left[i] == right[i])
                continue;
            bool leftSurrogate = char.IsSurrogate(left[i]);
            return leftSurrogate != char.IsSurrogate(right[i]) ? (leftSurrogate ? 1 : -1) : left[i].CompareTo(right[i]);
        }
        return left.Length.CompareTo(right.Length);
    }

    private IEnumerable<string> IndexedTerms(FtsTerm term)
    {
        if (!term.IsPrefix)
        {
            if (_postings.ContainsKey(term.Text))
                yield return term.Text;
            yield break;
        }

        string[] terms = SortedTerms();
        int low = Array.BinarySearch(terms, term.Text, Comparer<string>.Create(CompareUtf8));
        for (int i = low < 0 ? ~low : low; i < terms.Length && terms[i].StartsWith(term.Text, StringComparison.Ordinal); i++)
            yield return terms[i];
    }

    private List<long> TermPositions(FtsTerm term, long rowid)
    {
        List<long>? positions = null;
        bool merged = false;
        foreach (string text in IndexedTerms(term))
        {
            if (!_postings[text].TryGetValue(rowid, out List<long>? found))
                continue;
            if (positions == null)
            {
                positions = found;
                continue;
            }
            positions = merged ? positions : new List<long>(positions);
            positions.AddRange(found);
            merged = true;
        }
        if (merged)
            positions!.Sort();
        return positions ?? new List<long>();
    }

    private List<long> PositionsOf(FtsPhrase phrase, HashSet<int>? columns, long rowid)
    {
        var result = new List<long>();
        List<long> starts = TermPositions(phrase.Terms[0], rowid);
        var following = new List<long>[phrase.Terms.Count];
        for (int i = 1; i < following.Length; i++)
            following[i] = TermPositions(phrase.Terms[i], rowid);

        foreach (long start in starts)
        {
            if ((columns != null && !columns.Contains((int)(start >> ColumnShift))) || (phrase.IsFirstInColumn && (uint)start != 0))
                continue;
            bool matches = true;
            for (int i = 1; i < following.Length && matches; i++)
                matches = following[i].BinarySearch(start + i) >= 0;
            if (matches)
                result.Add(start);
        }
        return result;
    }

    private List<long>[]? PhrasePositions(FtsNode node, long rowid)
    {
        var positions = new List<long>[node.Phrases.Count];
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = PositionsOf(node.Phrases[i], node.Columns, rowid);
            if (positions[i].Count == 0)
                return null;
        }
        return positions.Length == 1 ? positions : KeepNearPositions(node, positions);
    }

    private static List<long>[]? KeepNearPositions(FtsNode node, List<long>[] positions)
    {
        int count = positions.Length;
        var next = new int[count];
        var kept = new List<long>[count];
        for (int i = 0; i < count; i++)
            kept[i] = new List<long>();

        while (true)
        {
            if (!MoveIntoRange(node, positions, next))
                break;
            int advanced = 0;
            for (int i = 0; i < count; i++)
            {
                long position = positions[i][next[i]];
                if (kept[i].Count == 0 || kept[i][^1] != position)
                    kept[i].Add(position);
                if (Upcoming(positions[i], next[i]) < Upcoming(positions[advanced], next[advanced]))
                    advanced = i;
            }
            if (++next[advanced] >= positions[advanced].Count)
                break;
        }
        return kept[0].Count > 0 ? kept : null;
    }

    private static long Upcoming(List<long> positions, int current)
        => current + 1 < positions.Count ? positions[current + 1] : long.MaxValue;

    private static bool MoveIntoRange(FtsNode node, List<long>[] positions, int[] next)
    {
        long last = positions[0][next[0]];
        bool inRange;
        do
        {
            inRange = true;
            for (int i = 0; i < positions.Length; i++)
            {
                long first = last - node.Phrases[i].Terms.Count - node.Distance;
                long position = positions[i][next[i]];
                if (position >= first && position <= last)
                    continue;
                inRange = false;
                while (positions[i][next[i]] < first)
                {
                    if (++next[i] >= positions[i].Count)
                        return false;
                }
                last = Math.Max(last, positions[i][next[i]]);
            }
        }
        while (!inRange);
        return true;
    }

    private bool Matches(FtsNode node, long rowid, List<FtsPhraseInstance> instances)
    {
        int before = instances.Count;
        switch (node.Kind)
        {
            case FtsNodeKind.Phrases:
            {
                List<long>[]? positions = PhrasePositions(node, rowid);
                if (positions == null)
                    return false;
                for (int i = 0; i < positions.Length; i++)
                    AddInstances(node.Phrases[i], positions[i], instances);
                return true;
            }
            case FtsNodeKind.And:
                foreach (FtsNode child in node.Children)
                {
                    if (Matches(child, rowid, instances))
                        continue;
                    instances.RemoveRange(before, instances.Count - before);
                    return false;
                }
                return true;
            case FtsNodeKind.Or:
            {
                bool matched = false;
                foreach (FtsNode child in node.Children)
                    matched |= Matches(child, rowid, instances);
                return matched;
            }
            case FtsNodeKind.Not:
                if (!Matches(node.Children[0], rowid, instances))
                    return false;
                if (!Matches(node.Children[1], rowid, new List<FtsPhraseInstance>()))
                    return true;
                instances.RemoveRange(before, instances.Count - before);
                return false;
            default:
                return false;
        }
    }

    private static void AddInstances(FtsPhrase phrase, List<long> positions, List<FtsPhraseInstance> instances)
    {
        foreach (long position in positions)
            instances.Add(new FtsPhraseInstance(phrase.Ordinal, (int)(position >> ColumnShift), (int)(uint)position, phrase.Terms.Count));
    }

    public List<FtsPhraseInstance> FindPhraseInstances(long rowid, string? query)
    {
        var instances = new List<FtsPhraseInstance>();
        if (query == null || !Docs.ContainsKey(rowid))
            return instances;
        Matches(Parse(query).Root, rowid, instances);
        instances.Sort(static (a, b) =>
            a.Column != b.Column ? a.Column.CompareTo(b.Column) :
            a.Token != b.Token ? a.Token.CompareTo(b.Token) : a.Phrase.CompareTo(b.Phrase));
        return instances;
    }

    public double Rank(long rowid, string? query, IReadOnlyList<double> columnWeights)
    {
        if (query == null || !DocLengths.TryGetValue(rowid, out int length))
            return -0.0;
        FtsQuery parsed = Parse(query);
        _lastQueryWeights ??= InverseFrequencies(parsed);
        var frequencies = new double[parsed.Phrases.Count];
        foreach (FtsPhraseInstance instance in FindPhraseInstances(rowid, query))
            frequencies[instance.Phrase] += instance.Column - 1 < columnWeights.Count ? columnWeights[instance.Column - 1] : 1.0;

        double averageLength = (double)_totalTokens / Docs.Count;
        double score = 0.0;
        for (int i = 0; i < frequencies.Length; i++)
        {
            score += _lastQueryWeights[i] * (frequencies[i] * (TermSaturation + 1.0) /
                (frequencies[i] + TermSaturation * (1 - LengthNormalization + LengthNormalization * length / averageLength)));
        }
        return -1.0 * score;
    }

    private double[] InverseFrequencies(FtsQuery query)
    {
        var weights = new double[query.Phrases.Count];
        for (int i = 0; i < weights.Length; i++)
        {
            var node = new FtsNode(FtsNodeKind.Phrases) { Columns = query.Phrases[i].Columns };
            node.Phrases.Add(query.Phrases[i].Phrase);
            int rows = RowsWithPhrases(node).Count;
            double weight = Math.Log((Docs.Count - rows + 0.5) / (rows + 0.5));
            weights[i] = weight <= 0.0 ? LeastFrequencyWeight : weight;
        }
        return weights;
    }
}
