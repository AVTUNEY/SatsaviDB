namespace SatsaviDB.Compiler;

internal readonly record struct FtsTerm(string Text, bool IsPrefix);

internal sealed class FtsPhrase
{
    public List<FtsTerm> Terms { get; } = new();

    public bool IsFirstInColumn { get; set; }

    public int Ordinal { get; set; }
}

internal enum FtsNodeKind { Nothing, Phrases, And, Or, Not }

internal sealed class FtsNode
{
    public FtsNode(FtsNodeKind kind)
    {
        Kind = kind;
    }

    public FtsNodeKind Kind { get; set; }

    public List<FtsNode> Children { get; } = new();

    public List<FtsPhrase> Phrases { get; } = new();

    public int Distance { get; set; } = FtsQueryParser.DefaultDistance;

    public HashSet<int>? Columns { get; set; }
}

internal sealed class FtsQuery
{
    public FtsQuery(string text, FtsNode root)
    {
        Text = text;
        Root = root;
        CollectPhrases(root);
    }

    public string Text { get; }

    public FtsNode Root { get; }

    public List<(FtsPhrase Phrase, HashSet<int>? Columns)> Phrases { get; } = new();

    private void CollectPhrases(FtsNode node)
    {
        foreach (FtsPhrase phrase in node.Phrases)
        {
            phrase.Ordinal = Phrases.Count;
            Phrases.Add((phrase, node.Columns));
        }
        foreach (FtsNode child in node.Children)
            CollectPhrases(child);
    }
}

internal sealed class FtsQueryParser
{
    internal const int DefaultDistance = 10;

    private const char EndOfQuery = '\0';
    private const char Word = 'w';
    private const char AndOperator = 'A';
    private const char OrOperator = 'O';
    private const char NotOperator = 'N';

    private readonly string _query;
    private readonly FtsTokenizer _tokenizer;
    private readonly IReadOnlyList<string> _columns;
    private readonly List<(char Kind, string Text)> _tokens = new();
    private int _next;

    private FtsQueryParser(string query, FtsTokenizer tokenizer, IReadOnlyList<string> columns)
    {
        _query = query;
        _tokenizer = tokenizer;
        _columns = columns;
    }

    internal static FtsQuery Parse(string query, FtsTokenizer tokenizer, IReadOnlyList<string> columns)
    {
        var parser = new FtsQueryParser(query, tokenizer, columns);
        parser.ReadTokens();
        FtsNode root = parser.ParseOr();
        parser.Expect(EndOfQuery);
        return new FtsQuery(query, root);
    }

    internal static bool IsBareword(char c)
        => char.IsAsciiLetterOrDigit(c) || c is '_' or '\x1a' || c >= 0x80;

    private char Kind => _tokens[_next].Kind;

    private static SatsaviException SyntaxError(string near) => new($"fts5: syntax error near \"{near}\"");

    private void Expect(char kind)
    {
        if (Kind != kind)
            throw SyntaxError(_tokens[_next].Text);
        if (kind != EndOfQuery)
            _next++;
    }

    private void ReadTokens()
    {
        int position = 0;
        while (position < _query.Length)
        {
            char c = _query[position];
            if (c is ' ' or '\t' or '\n' or '\r')
            {
                position++;
                continue;
            }

            if (c is '(' or ')' or '{' or '}' or ':' or ',' or '+' or '*' or '-' or '^')
            {
                _tokens.Add((c, c.ToString()));
                position++;
                continue;
            }

            if (c == '"')
            {
                _tokens.Add((Word, ReadQuoted(ref position)));
                continue;
            }

            int start = position;
            while (position < _query.Length && IsBareword(_query[position]))
                position++;
            if (position == start)
            {
                _tokens.Add(('?', c.ToString()));
                break;
            }
            string word = _query[start..position];
            _tokens.Add((word switch { "AND" => AndOperator, "OR" => OrOperator, "NOT" => NotOperator, _ => Word }, word));
        }

        _tokens.Add((EndOfQuery, ""));
    }

    private string ReadQuoted(ref int position)
    {
        var text = new System.Text.StringBuilder();
        for (position++; position < _query.Length; position++)
        {
            if (_query[position] != '"')
            {
                text.Append(_query[position]);
                continue;
            }
            if (position + 1 >= _query.Length || _query[position + 1] != '"')
            {
                position++;
                return text.ToString();
            }
            text.Append('"');
            position++;
        }
        throw new SatsaviException("unterminated string");
    }

    private FtsNode ParseOr()
    {
        FtsNode left = ParseAnd();
        while (Kind == OrOperator)
        {
            _next++;
            left = Combine(FtsNodeKind.Or, left, ParseAnd());
        }
        return left;
    }

    private FtsNode ParseAnd()
    {
        FtsNode left = ParseNot();
        while (Kind == AndOperator)
        {
            _next++;
            left = Combine(FtsNodeKind.And, left, ParseNot());
        }
        return left;
    }

    private FtsNode ParseNot()
    {
        FtsNode left = ParseOperand();
        while (Kind == NotOperator)
        {
            _next++;
            left = Combine(FtsNodeKind.Not, left, ParseOperand());
        }
        return left;
    }

    private FtsNode ParseOperand()
    {
        if (Kind == '(')
            return ParseGroup();

        HashSet<int>? columns = ParseColumnFilter();
        if (columns != null && Kind == '(')
        {
            FtsNode group = ParseGroup();
            Restrict(group, columns);
            return group;
        }

        FtsNode list = ParsePhrases(columns);
        while (Kind is Word or '^' or '{' or '-')
            list = CombineImplicitly(list, ParsePhrases(ParseColumnFilter()));
        return list;
    }

    private FtsNode ParseGroup()
    {
        Expect('(');
        FtsNode group = ParseOr();
        Expect(')');
        return group;
    }

    private HashSet<int>? ParseColumnFilter()
    {
        bool excluded = Kind == '-';
        if (!excluded && Kind != '{' && !(Kind == Word && _tokens[_next + 1].Kind == ':'))
            return null;
        if (excluded)
            _next++;

        var named = new HashSet<int>();
        if (Kind == '{')
        {
            _next++;
            do
            {
                string name = _tokens[_next].Text;
                Expect(Word);
                named.Add(ColumnNamed(name));
            }
            while (Kind != '}');
            _next++;
        }
        else
        {
            string name = _tokens[_next].Text;
            Expect(Word);
            named.Add(ColumnNamed(name));
        }
        Expect(':');
        if (!excluded)
            return named;

        var others = new HashSet<int>();
        for (int column = 1; column <= _columns.Count; column++)
        {
            if (!named.Contains(column))
                others.Add(column);
        }
        return others;
    }

    private int ColumnNamed(string name)
    {
        for (int i = 0; i < _columns.Count; i++)
        {
            if (Infrastructure.Common.SqlIdentifier.Equals(_columns[i], name))
                return i + 1;
        }
        throw new SatsaviException($"no such column: {name}");
    }

    private FtsNode ParsePhrases(HashSet<int>? columns)
    {
        var node = new FtsNode(FtsNodeKind.Phrases);
        if (Kind == Word && _tokens[_next + 1].Kind == '(')
        {
            if (_tokens[_next].Text != "NEAR")
                throw SyntaxError(_tokens[_next].Text);
            _next += 2;
            do
            {
                AddPhrase(node, ParsePhrase());
            }
            while (Kind == Word);
            if (Kind == ',')
            {
                _next++;
                string distance = _tokens[_next].Text;
                Expect(Word);
                if (distance.Length == 0 || !distance.All(char.IsAsciiDigit))
                    throw new SatsaviException($"expected integer, got \"{distance}\"");
                node.Distance = int.TryParse(distance, out int parsed) ? parsed : int.MaxValue / 2;
            }
            Expect(')');
        }
        else
        {
            bool first = Kind == '^';
            if (first)
                _next++;
            FtsPhrase phrase = ParsePhrase();
            phrase.IsFirstInColumn = first && phrase.Terms.Count > 0;
            AddPhrase(node, phrase);
        }

        if (node.Phrases[0].Terms.Count == 0)
            return new FtsNode(FtsNodeKind.Nothing);
        if (columns != null)
            Restrict(node, columns);
        return node;
    }

    private static void AddPhrase(FtsNode node, FtsPhrase phrase)
    {
        if (node.Phrases.Count > 0 && node.Phrases[^1].Terms.Count == 0)
            node.Phrases[^1] = phrase;
        else if (node.Phrases.Count == 0 || phrase.Terms.Count > 0)
            node.Phrases.Add(phrase);
    }

    private FtsPhrase ParsePhrase()
    {
        var phrase = new FtsPhrase();
        while (true)
        {
            string text = _tokens[_next].Text;
            Expect(Word);
            bool prefix = Kind == '*';
            if (prefix)
                _next++;
            List<FtsToken> tokens = _tokenizer.Tokenize(text);
            for (int i = 0; i < tokens.Count; i++)
                phrase.Terms.Add(new FtsTerm(tokens[i].Text, prefix && i == tokens.Count - 1));
            if (Kind != '+')
                return phrase;
            _next++;
        }
    }

    private static FtsNode Combine(FtsNodeKind kind, FtsNode left, FtsNode right)
    {
        var node = new FtsNode(kind);
        AddOperand(node, left);
        AddOperand(node, right);
        return node;
    }

    private static void AddOperand(FtsNode parent, FtsNode child)
    {
        if (parent.Kind != FtsNodeKind.Not && child.Kind == parent.Kind)
            parent.Children.AddRange(child.Children);
        else
            parent.Children.Add(child);
    }

    private static FtsNode CombineImplicitly(FtsNode left, FtsNode right)
    {
        if (right.Kind == FtsNodeKind.Nothing)
            return left;
        if (left.Kind == FtsNodeKind.Nothing)
            return right;
        if (left.Kind == FtsNodeKind.And && left.Children[^1].Kind == FtsNodeKind.Nothing)
        {
            left.Children[^1] = right;
            return left;
        }
        return Combine(FtsNodeKind.And, left, right);
    }

    private static void Restrict(FtsNode node, HashSet<int> columns)
    {
        if (node.Kind == FtsNodeKind.Phrases)
        {
            if (node.Columns == null)
                node.Columns = new HashSet<int>(columns);
            else
                node.Columns.IntersectWith(columns);
            if (node.Columns.Count == 0)
                node.Kind = FtsNodeKind.Nothing;
            return;
        }
        foreach (FtsNode child in node.Children)
            Restrict(child, columns);
    }
}
