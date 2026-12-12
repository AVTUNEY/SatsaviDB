using System.Collections.Generic;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static partial class BuiltinFunctions
{
    private sealed class FtsHighlighter
    {
        private readonly string _text;
        private readonly List<FtsToken> _tokens;
        private readonly List<(int Start, int End)> _ranges;
        private readonly string _open;
        private readonly string _close;
        private readonly StringBuilder _output = new();
        private int _range;
        private int _offset;
        private bool _isOpen;

        internal FtsHighlighter(string text, List<FtsToken> tokens, List<(int Start, int End)> ranges, string open,
            string close)
        {
            _text = text;
            _tokens = tokens;
            _ranges = ranges;
            _open = open;
            _close = close;
        }

        private int RangeStart => _range < _ranges.Count ? _ranges[_range].Start : -1;

        private int RangeEnd => _range < _ranges.Count ? _ranges[_range].End : -1;

        internal string Highlight()
        {
            for (int position = 0; position < _tokens.Count; position++)
                VisitToken(position, -1, -1);
            if (_isOpen)
                _output.Append(_close);
            _output.Append(_text, _offset, _text.Length - _offset);
            return _output.ToString();
        }

        internal string Snippet(int first, int last, int tokenCount, string ellipsis)
        {
            if (first > 0)
                _output.Append(ellipsis);
            while (RangeStart >= 0 && RangeStart < first)
                _range++;
            for (int position = 0; position < _tokens.Count; position++)
                VisitToken(position, first, last);
            if (_isOpen)
                _output.Append(_close);
            if (last >= tokenCount - 1)
                _output.Append(_text, _offset, _text.Length - _offset);
            else
                _output.Append(ellipsis);
            return _output.ToString();
        }

        private void VisitToken(int position, int first, int last)
        {
            var token = _tokens[position];
            if (last >= 0)
            {
                if (position < first || position > last)
                    return;
                if (first > 0 && position == first)
                    _offset = token.Start;
            }

            if (_isOpen && (position <= RangeStart || RangeStart < 0) && token.Start > _offset)
            {
                _output.Append(_close);
                _isOpen = false;
            }

            if (position == RangeStart && !_isOpen)
            {
                _output.Append(_text, _offset, token.Start - _offset);
                _output.Append(_open);
                _offset = token.Start;
                _isOpen = true;
            }

            if (position == RangeEnd)
            {
                if (!_isOpen)
                {
                    _output.Append(_open);
                    _isOpen = true;
                }
                _output.Append(_text, _offset, token.End - _offset);
                _offset = token.End;
                _range++;
            }

            if (last >= 0 && position == last)
            {
                if (_isOpen)
                {
                    if (RangeStart >= 0 && position >= RangeStart)
                    {
                        _output.Append(_text, _offset, token.End - _offset);
                        _offset = token.End;
                    }
                    _output.Append(_close);
                    _isOpen = false;
                }
                _output.Append(_text, _offset, token.End - _offset);
                _offset = token.End;
            }
        }
    }

    private static void FtsFunctionWithoutTable(SatsaviContext ctx, Mem[] args) => ctx.SetNull();

    private static void FtsRankWithoutTable(SatsaviContext ctx, Mem[] args) => ctx.SetDouble(0.0);

    private static bool TryReadFtsDocument(SatsaviContext ctx, Mem[] args, out FtsIndex index, out long rowid,
        out string? query, out string?[] values)
    {
        index = null!;
        rowid = 0;
        query = null;
        values = [];
        if (ctx.Db is not SatsaviConnection connection || (args[1].Flags & MemFlags.Int) == 0)
            return false;
        string? tableName = StrVal(args[0]);
        if ((tableName == null ? null : connection.FindFtsTable(tableName))?.FtsIndex is not { } found)
            return false;
        rowid = args[1].I;
        if (!found.Docs.TryGetValue(rowid, out string?[]? document))
            return false;
        index = found;
        query = (args[2].Flags & MemFlags.Null) != 0 ? null : StrVal(args[2]);
        values = document;
        return true;
    }

    private static void FtsRankRow(SatsaviContext ctx, Mem[] args)
    {
        if (TryReadFtsDocument(ctx, args, out var index, out long rowid, out string? query, out _) && query != null)
            ctx.SetDouble(index.Rank(rowid, query, []));
        else
            ctx.SetNull();
    }

    private static void FtsBm25Row(SatsaviContext ctx, Mem[] args)
    {
        if (!TryReadFtsDocument(ctx, args, out var index, out long rowid, out string? query, out _))
        {
            ctx.SetNull();
            return;
        }

        var weights = new double[ctx.ArgCount - 3];
        for (int i = 0; i < weights.Length; i++)
            weights[i] = Dbl(args[i + 3]);
        ctx.SetDouble(index.Rank(rowid, query, weights));
    }

    private static int FtsIntArgument(in Mem value)
    {
        if ((value.Flags & MemFlags.Int) != 0)
            return (int)value.I;
        if ((value.Flags & MemFlags.Real) != 0)
            return (int)value.R;
        return int.TryParse(StrVal(value), out int parsed) ? parsed : 0;
    }

    private static List<(int Start, int End)> CoalescedRanges(List<FtsPhraseInstance> instances, int column)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var instance in instances)
        {
            if (instance.Column != column)
                continue;
            int end = instance.Token + instance.Length - 1;
            if (ranges.Count > 0 && instance.Token <= ranges[^1].End)
            {
                if (end > ranges[^1].End)
                    ranges[^1] = (ranges[^1].Start, end);
                continue;
            }
            ranges.Add((instance.Token, end));
        }

        return ranges;
    }

    private static void FtsHighlightRow(SatsaviContext ctx, Mem[] args)
    {
        if (!TryReadFtsDocument(ctx, args, out var index, out long rowid, out string? query, out var values))
        {
            ctx.SetNull();
            return;
        }

        int column = FtsIntArgument(args[3]) + 1;
        string? text = column >= 1 && column < values.Length ? values[column] : "";
        if (text == null)
        {
            ctx.SetNull();
            return;
        }


        var ranges = CoalescedRanges(index.FindPhraseInstances(rowid, query), column);
        var highlighter = new FtsHighlighter(text, index.Tokenizer.Tokenize(text), ranges,
            StrVal(args[4]) ?? "", StrVal(args[5]) ?? "");
        ctx.SetText(highlighter.Highlight());
    }

    private static void FtsSnippetRow(SatsaviContext ctx, Mem[] args)
    {
        if (!TryReadFtsDocument(ctx, args, out var index, out long rowid, out string? query, out var values))
        {
            ctx.SetNull();
            return;
        }

        int requestedColumn = FtsIntArgument(args[3]);
        int tokenCount = FtsIntArgument(args[7]);
        var instances = index.FindPhraseInstances(rowid, query);
        int bestScore = 0;
        int bestColumn = requestedColumn >= 0 ? requestedColumn + 1 : 1;
        int bestStart = 0;
        for (int column = 1; column < values.Length; column++)
        {
            if (requestedColumn >= 0 && column != requestedColumn + 1)
                continue;
            var tokens = index.Tokenizer.Tokenize(values[column]);
            var sentenceStarts = SentenceStarts(values[column], tokens);
            foreach (var instance in instances)
            {
                if (instance.Column != column)
                    continue;
                int score = SnippetScore(instances, column, instance.Token, tokenCount, tokens.Count, out int start);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestColumn = column;
                    bestStart = start;
                }

                if (sentenceStarts.Count == 0 || tokens.Count <= tokenCount)
                    continue;
                int sentence = 0;
                while (sentence < sentenceStarts.Count - 1 && sentenceStarts[sentence + 1] <= instance.Token)
                    sentence++;
                if (sentenceStarts[sentence] >= instance.Token)
                    continue;
                score = SnippetScore(instances, column, sentenceStarts[sentence], tokenCount, tokens.Count, out _) +
                        (sentenceStarts[sentence] == 0 ? 120 : 100);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestColumn = column;
                    bestStart = sentenceStarts[sentence];
                }
            }
        }

        string? text = bestColumn < values.Length ? values[bestColumn] : "";
        if (text == null)
        {
            ctx.SetNull();
            return;
        }

        var bestTokens = index.Tokenizer.Tokenize(text);
        var highlighter = new FtsHighlighter(text, bestTokens, CoalescedRanges(instances, bestColumn),
            StrVal(args[4]) ?? "", StrVal(args[5]) ?? "");
        ctx.SetText(highlighter.Snippet(bestStart, bestStart + tokenCount - 1, bestTokens.Count, StrVal(args[6]) ?? ""));
    }

    private static int SnippetScore(List<FtsPhraseInstance> instances, int column, int start, int tokenCount,
        int columnTokens, out int adjustedStart)
    {
        var seen = new HashSet<int>();
        int score = 0;
        int first = -1;
        int last = 0;
        foreach (var instance in instances)
        {
            if (instance.Column != column || instance.Token < start || instance.Token >= start + tokenCount)
                continue;
            score += seen.Add(instance.Phrase) ? 1000 : 1;
            if (first < 0)
                first = instance.Token;
            last = instance.Token + instance.Length;
        }

        long adjusted = first - (tokenCount - (last - first)) / 2;
        if (adjusted + tokenCount > columnTokens)
            adjusted = columnTokens - tokenCount;
        if (adjusted < 0)
            adjusted = 0;
        adjustedStart = (int)adjusted;
        return score;
    }

    private static List<int> SentenceStarts(string? text, List<FtsToken> tokens)
    {
        var starts = new List<int>();
        if (text == null)
            return starts;
        for (int position = 0; position < tokens.Count; position++)
        {
            if (position == 0)
            {
                starts.Add(0);
                continue;
            }

            int i = tokens[position].Start - 1;
            char c = '\0';
            for (; i >= 0; i--)
            {
                c = text[i];
                if (c is not (' ' or '\t' or '\n' or '\r'))
                    break;
            }
            if (i != tokens[position].Start - 1 && c is '.' or ':')
                starts.Add(position);
        }

        return starts;
    }
}
