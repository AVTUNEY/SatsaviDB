namespace SatsaviDB.Compiler;

internal static class PorterStemmer
{
    private const int ShortestStemmedWord = 3;
    private const int LongestStemmedWord = 64;

    internal static string Stem(string word)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(word) is < ShortestStemmedWord or > LongestStemmedWord)
            return word;

        Span<char> buffer = stackalloc char[word.Length + 2];
        word.AsSpan().CopyTo(buffer);
        int length = RemovePlural(buffer, word.Length);
        length = RemovePastAndProgressive(buffer, length);
        if (buffer[length - 1] == 'y' && ContainsVowel(buffer[..(length - 1)]))
            buffer[length - 1] = 'i';

        length = ReplaceSuffix(buffer, length, s_derivationalSuffixes);
        length = ReplaceSuffix(buffer, length, s_adjectivalSuffixes);
        length = RemoveResidualSuffix(buffer, length);
        length = RemoveFinalE(buffer, length);
        if (length > 1 && buffer[length - 1] == 'l' && buffer[length - 2] == 'l' && Measure(buffer[..(length - 1)]) > 1)
            length--;

        ReadOnlySpan<char> stem = buffer[..length];
        return stem.SequenceEqual(word) ? word : new string(stem);
    }

    private static int RemovePlural(Span<char> word, int length)
    {
        if (word[length - 1] != 's')
            return length;
        if (word[length - 2] == 'e')
        {
            bool keepsStem = (length > 4 && word[length - 4] == 's' && word[length - 3] == 's') || (length > 3 && word[length - 3] == 'i');
            return keepsStem ? length - 2 : length - 1;
        }
        return word[length - 2] == 's' ? length : length - 1;
    }

    private static int RemovePastAndProgressive(Span<char> word, int length)
    {
        if (EndsWith(word, length, "eed"))
            return length > 3 && Measure(word[..(length - 3)]) > 0 ? length - 1 : length;

        int suffix = EndsWith(word, length, "ed") ? 2 : EndsWith(word, length, "ing") ? 3 : 0;
        if (suffix == 0 || length <= suffix || !ContainsVowel(word[..(length - suffix)]))
            return length;

        length -= suffix;
        if (EndsWith(word, length, "at") || EndsWith(word, length, "bl") || EndsWith(word, length, "iz"))
        {
            word[length++] = 'e';
            return length;
        }

        char last = word[length - 1];
        if (length > 1 && !IsVowel(last) && last is not ('l' or 's' or 'z') && word[length - 2] == last)
            return length - 1;
        if (Measure(word[..length]) == 1 && EndsWithShortSyllable(word[..length]))
            word[length++] = 'e';
        return length;
    }

    private static int ReplaceSuffix(Span<char> word, int length, (string Suffix, string Replacement)[] rules)
    {
        foreach (var (suffix, replacement) in rules)
        {
            if (length <= suffix.Length || !EndsWith(word, length, suffix))
                continue;
            int stem = length - suffix.Length;
            if (Measure(word[..stem]) == 0)
                return length;
            replacement.CopyTo(word[stem..]);
            return stem + replacement.Length;
        }
        return length;
    }

    private static int RemoveResidualSuffix(Span<char> word, int length)
    {
        foreach (string suffix in s_residualSuffixes)
        {
            if (length <= suffix.Length || !EndsWith(word, length, suffix))
                continue;
            int stem = length - suffix.Length;
            bool removable = suffix != "ion" || word[stem - 1] is 's' or 't';
            return removable && Measure(word[..stem]) > 1 ? stem : length;
        }
        return length;
    }

    private static int RemoveFinalE(Span<char> word, int length)
    {
        if (word[length - 1] != 'e')
            return length;
        ReadOnlySpan<char> stem = word[..(length - 1)];
        int measure = Measure(stem);
        return measure > 1 || (measure == 1 && !EndsWithShortSyllable(stem)) ? length - 1 : length;
    }

    private static bool EndsWith(ReadOnlySpan<char> word, int length, string suffix)
        => word[..length].EndsWith(suffix, StringComparison.Ordinal);

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static bool IsConsonant(ReadOnlySpan<char> word, int index)
    {
        char c = word[index];
        if (IsVowel(c))
            return false;
        return c != 'y' || index == 0 || !IsConsonant(word, index - 1);
    }

    private static bool ContainsVowel(ReadOnlySpan<char> word)
    {
        for (int i = 0; i < word.Length; i++)
        {
            if (!IsConsonant(word, i))
                return true;
        }
        return false;
    }

    private static int Measure(ReadOnlySpan<char> word)
    {
        int measure = 0;
        bool afterVowel = false;
        for (int i = 0; i < word.Length; i++)
        {
            bool consonant = IsConsonant(word, i);
            if (consonant && afterVowel)
                measure++;
            afterVowel = !consonant;
        }
        return measure;
    }

    private static bool EndsWithShortSyllable(ReadOnlySpan<char> word)
    {
        int last = word.Length - 1;
        return last >= 2 && word[last] is not ('w' or 'x' or 'y') &&
               IsConsonant(word, last) && !IsConsonant(word, last - 1) && IsConsonant(word, last - 2);
    }

    private static readonly (string, string)[] s_derivationalSuffixes =
    [
        ("ational", "ate"), ("tional", "tion"), ("enci", "ence"), ("anci", "ance"), ("izer", "ize"), ("logi", "log"),
        ("bli", "ble"), ("alli", "al"), ("entli", "ent"), ("eli", "e"), ("ousli", "ous"), ("ization", "ize"),
        ("ation", "ate"), ("ator", "ate"), ("alism", "al"), ("iveness", "ive"), ("fulness", "ful"), ("ousness", "ous"),
        ("aliti", "al"), ("iviti", "ive"), ("biliti", "ble"),
    ];

    private static readonly (string, string)[] s_adjectivalSuffixes =
    [
        ("icate", "ic"), ("ative", ""), ("alize", "al"), ("iciti", "ic"), ("ical", "ic"), ("ful", ""), ("ness", ""),
    ];

    private static readonly string[] s_residualSuffixes =
    [
        "al", "ance", "ence", "er", "ic", "able", "ible", "ant", "ement", "ment", "ent", "ion", "ou", "ism", "ate",
        "iti", "ous", "ive", "ize",
    ];
}
