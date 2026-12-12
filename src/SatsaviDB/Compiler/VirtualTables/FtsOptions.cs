using System.Text;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class FtsOptions
{
    internal List<string> Columns { get; } = new();

    internal HashSet<int> UnindexedColumns { get; } = new();

    internal FtsTokenizer Tokenizer { get; private set; } = FtsTokenizer.Default;

    private bool _hasTokenizer;

    internal static FtsOptions Parse(string tableName, IReadOnlyList<string> arguments, bool strict)
    {
        var options = new FtsOptions();
        foreach (string argument in arguments)
        {
            try
            {
                options.ReadArgument(argument);
            }
            catch (SatsaviException) when (!strict)
            {
                continue;
            }
        }

        if (strict && (options.Columns.Count == 0 || HasRepeatedName(tableName, options.Columns)))
            throw new SatsaviException($"vtable constructor failed: {tableName}");
        return options;
    }

    private static bool HasRepeatedName(string tableName, List<string> columns)
    {
        var names = new HashSet<string>(SqlIdentifier.Comparer) { tableName };
        return !columns.TrueForAll(names.Add);
    }

    private void ReadArgument(string argument)
    {
        int position = 0;
        SkipSpaces(argument, ref position);
        bool quoted = position < argument.Length && IsQuote(argument[position]);
        string first = ReadWord(argument, ref position) ?? throw ParseError(argument);
        SkipSpaces(argument, ref position);
        if (position < argument.Length && argument[position] == '=' && !quoted)
        {
            position++;
            SkipSpaces(argument, ref position);
            string value = position < argument.Length ? ReadWord(argument, ref position) ?? throw ParseError(argument) : "";
            RequireEnd(argument, position);
            ReadOption(first, value);
            return;
        }

        string? second = position < argument.Length ? ReadWord(argument, ref position) ?? throw ParseError(argument) : null;
        RequireEnd(argument, position);
        ReadColumn(first, second);
    }

    private static void RequireEnd(string argument, int position)
    {
        SkipSpaces(argument, ref position);
        if (position < argument.Length)
            throw ParseError(argument);
    }

    private static SatsaviException ParseError(string argument) => new($"parse error in \"{argument}\"");

    private void ReadOption(string name, string value)
    {
        switch (name.ToLowerInvariant())
        {
            case "tokenize":
                if (_hasTokenizer)
                    throw new SatsaviException("multiple tokenize=... directives");
                _hasTokenizer = true;
                Tokenizer = FtsTokenizer.Create(SplitWords(value));
                return;
            case "prefix" or "content" or "content_rowid" or "columnsize" or "detail" or "contentless_delete" or
                "contentless_unindexed" or "tokendata" or "locale":
                return;
            default:
                throw new SatsaviException($"unrecognized option: \"{name}\"");
        }
    }

    private void ReadColumn(string name, string? option)
    {
        if (SqlIdentifier.Equals(name, "rank") || SqlIdentifier.Equals(name, "rowid"))
            throw new SatsaviException($"reserved fts5 column name: {name}");
        if (option != null && !SqlIdentifier.Equals(option, "unindexed"))
            throw new SatsaviException($"unrecognized column option: {option}");
        Columns.Add(name);
        if (option != null)
            UnindexedColumns.Add(Columns.Count);
    }

    private static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        int position = 0;
        SkipSpaces(text, ref position);
        while (position < text.Length)
        {
            words.Add(ReadWord(text, ref position) ?? throw new SatsaviException("parse error in tokenize directive"));
            SkipSpaces(text, ref position);
        }
        return words;
    }

    private static string? ReadWord(string text, ref int position)
    {
        if (position >= text.Length)
            return null;
        char quote = text[position];
        if (IsQuote(quote))
        {
            char close = quote == '[' ? ']' : quote;
            var word = new StringBuilder();
            for (position++; position < text.Length; position++)
            {
                if (text[position] != close)
                {
                    word.Append(text[position]);
                    continue;
                }
                if (quote == '[' || position + 1 >= text.Length || text[position + 1] != close)
                {
                    position++;
                    return word.ToString();
                }
                word.Append(close);
                position++;
            }
            return null;
        }

        int start = position;
        while (position < text.Length && FtsQueryParser.IsBareword(text[position]))
            position++;
        return position > start ? text[start..position] : null;
    }

    private static bool IsQuote(char c) => c is '\'' or '"' or '`' or '[';

    private static void SkipSpaces(string text, ref int position)
    {
        while (position < text.Length && text[position] is ' ' or '\t' or '\n' or '\r')
            position++;
    }
}
