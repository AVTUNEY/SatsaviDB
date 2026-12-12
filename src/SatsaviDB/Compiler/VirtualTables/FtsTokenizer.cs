using System.Globalization;
using System.Text;

namespace SatsaviDB.Compiler;

internal readonly record struct FtsToken(int Start, int End, string Text);

internal sealed class FtsTokenizer
{
    private const int TrigramLength = 3;

    private enum Splitter { Unicode, Ascii, Trigram }

    private Splitter _splitter;
    private bool _stems;
    private int _removedDiacritics = 1;
    private bool _caseSensitive;
    private HashSet<int>? _tokenCharacters;
    private HashSet<int>? _separators;

    internal static FtsTokenizer Default { get; } = new();

    internal static FtsTokenizer Porter { get; } = new() { _stems = true };

    internal static FtsTokenizer Create(IReadOnlyList<string> words)
    {
        var tokenizer = new FtsTokenizer();
        int option = 1;
        string name = words.Count == 0 ? "" : words[0].ToLowerInvariant();
        if (name == "porter")
        {
            tokenizer._stems = true;
            name = words.Count > 1 ? words[1].ToLowerInvariant() : "unicode61";
            option = Math.Min(2, words.Count);
        }

        tokenizer._splitter = name switch
        {
            "unicode61" => Splitter.Unicode,
            "ascii" => Splitter.Ascii,
            "trigram" => Splitter.Trigram,
            _ => throw new SatsaviException($"no such tokenizer: {name}"),
        };
        if (tokenizer._splitter == Splitter.Trigram)
            tokenizer._removedDiacritics = 0;
        if ((words.Count - option) % 2 != 0)
            throw InvalidOption();
        for (; option < words.Count; option += 2)
            tokenizer.SetOption(words[option].ToLowerInvariant(), words[option + 1]);
        return tokenizer;
    }

    private static SatsaviException InvalidOption() => new("error in tokenizer constructor");

    private void SetOption(string name, string value)
    {
        switch (name)
        {
            case "remove_diacritics" when _splitter != Splitter.Ascii && value is "0" or "1" or "2":
                _removedDiacritics = value[0] - '0';
                break;
            case "case_sensitive" when _splitter == Splitter.Trigram && value is "0" or "1":
                _caseSensitive = value == "1";
                break;
            case "tokenchars" when _splitter != Splitter.Trigram:
                AddCharacters(ref _tokenCharacters, value);
                break;
            case "separators" when _splitter != Splitter.Trigram:
                AddCharacters(ref _separators, value);
                break;
            case "categories" when _splitter == Splitter.Unicode:
                break;
            default:
                throw InvalidOption();
        }
    }

    private static void AddCharacters(ref HashSet<int>? characters, string value)
    {
        characters ??= new HashSet<int>();
        foreach (Rune rune in value.EnumerateRunes())
            characters.Add(rune.Value);
    }

    internal List<FtsToken> Tokenize(string? text)
    {
        var tokens = new List<FtsToken>();
        if (string.IsNullOrEmpty(text))
            return tokens;
        if (_splitter == Splitter.Trigram)
            SplitTrigrams(text, tokens);
        else
            SplitWords(text, tokens);
        return tokens;
    }

    private void SplitWords(string text, List<FtsToken> tokens)
    {
        var word = new StringBuilder();
        int start = -1;
        int position = 0;
        while (position < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(position), out Rune rune, out int length);
            if (IsTokenCharacter(rune))
            {
                if (start < 0)
                    start = position;
                AppendFolded(word, rune);
            }
            else if (start >= 0 && _splitter == Splitter.Unicode && IsDiacritic(rune))
            {
                if (_removedDiacritics == 0)
                    word.Append(rune.ToString());
            }
            else if (start >= 0)
            {
                AddWord(tokens, word, start, position);
                start = -1;
            }
            position += length;
        }

        if (start >= 0)
            AddWord(tokens, word, start, text.Length);
    }

    private void AddWord(List<FtsToken> tokens, StringBuilder word, int start, int end)
    {
        string token = word.ToString();
        word.Clear();
        tokens.Add(new FtsToken(start, end, _stems ? PorterStemmer.Stem(token) : token));
    }

    private void SplitTrigrams(string text, List<FtsToken> tokens)
    {
        var characters = new List<(int Start, int End, string Folded)>(text.Length);
        for (int position = 0; position < text.Length;)
        {
            Rune.DecodeFromUtf16(text.AsSpan(position), out Rune rune, out int length);
            var folded = new StringBuilder();
            if (_caseSensitive)
                folded.Append(rune.ToString());
            else
                AppendFolded(folded, rune);
            characters.Add((position, position + length, folded.ToString()));
            position += length;
        }

        for (int i = 0; i + TrigramLength <= characters.Count; i++)
            tokens.Add(new FtsToken(characters[i].Start, characters[i + TrigramLength - 1].End,
                characters[i].Folded + characters[i + 1].Folded + characters[i + 2].Folded));
    }

    private bool IsTokenCharacter(Rune rune)
    {
        if (_separators?.Contains(rune.Value) == true)
            return false;
        if (_tokenCharacters?.Contains(rune.Value) == true)
            return true;
        if (_splitter == Splitter.Ascii)
            return !rune.IsAscii || char.IsAsciiLetterOrDigit((char)rune.Value);
        return Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber or UnicodeCategory.PrivateUse;
    }

    private static bool IsDiacritic(Rune rune) => rune.Value is >= 768 and <= 817;

    private void AppendFolded(StringBuilder word, Rune rune)
    {
        if (rune.IsAscii)
        {
            word.Append(char.ToLowerInvariant((char)rune.Value));
            return;
        }

        if (_splitter == Splitter.Ascii)
        {
            word.Append(rune.ToString());
            return;
        }

        Rune folded = Fold(rune);
        if (_removedDiacritics > 0 && TryRemoveDiacritics(folded, out char plain))
            word.Append(plain);
        else
            word.Append(folded.ToString());
    }

    private static Rune Fold(Rune rune) => rune.Value switch
    {
        0x00B5 => new Rune(0x03BC),
        0x017F => new Rune('s'),
        0x03C2 => new Rune(0x03C3),
        0x03D0 => new Rune(0x03B2),
        0x03D1 => new Rune(0x03B8),
        0x03D5 => new Rune(0x03C6),
        0x03D6 => new Rune(0x03C0),
        0x03F0 => new Rune(0x03BA),
        0x03F1 => new Rune(0x03C1),
        0x03F5 => new Rune(0x03B5),
        0x1E9B => new Rune(0x1E61),
        0x1FBE => new Rune(0x03B9),
        _ => Rune.ToLowerInvariant(rune),
    };

    private bool TryRemoveDiacritics(Rune rune, out char plain)
    {
        plain = '\0';
        string decomposed = rune.ToString().Normalize(NormalizationForm.FormD);
        if (decomposed.Length < 2 || !char.IsAsciiLetter(decomposed[0]))
            return false;
        for (int i = 1; i < decomposed.Length; i++)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(decomposed[i]) != UnicodeCategory.NonSpacingMark)
                return false;
        }

        if (decomposed.Length > 2 && _removedDiacritics == 1)
            return false;
        plain = decomposed[0];
        return true;
    }
}
