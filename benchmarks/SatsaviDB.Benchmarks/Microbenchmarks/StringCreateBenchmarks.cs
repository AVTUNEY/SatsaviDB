using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class StringCreateBenchmarks
{
    private const string HexDigits = "0123456789ABCDEF";
    private readonly byte[] _blob = Enumerable.Range(0, 256).Select(static i => (byte)i).ToArray();
    private readonly string _plainText = new('a', 256);
    private readonly string _quotedText = string.Concat(Enumerable.Repeat("it's 'quoted'; ", 20));
    private readonly string _unicodeText = string.Concat(Enumerable.Repeat("A\u0301🙂👨‍👩‍👧‍👦 café ", 16));
    private const string ShortPlainText = "hello";
    private const string ShortQuotedText = "it's";

    [BenchmarkCategory("quote-short-plain"), Benchmark(Baseline = true)]
    public string QuoteShortPlainOriginal() => QuoteTextOriginal(ShortPlainText);

    [BenchmarkCategory("quote-short-plain"), Benchmark]
    public string QuoteShortPlainCreate() => QuoteTextCreate(ShortPlainText);

    [BenchmarkCategory("quote-short-escaped"), Benchmark(Baseline = true)]
    public string QuoteShortEscapedOriginal() => QuoteTextOriginal(ShortQuotedText);

    [BenchmarkCategory("quote-short-escaped"), Benchmark]
    public string QuoteShortEscapedCreate() => QuoteTextCreate(ShortQuotedText);

    [BenchmarkCategory("quote-plain"), Benchmark(Baseline = true)]
    public string QuotePlainOriginal() => QuoteTextOriginal(_plainText);

    [BenchmarkCategory("quote-plain"), Benchmark]
    public string QuotePlainCreate() => QuoteTextCreate(_plainText);

    [BenchmarkCategory("quote-escaped"), Benchmark(Baseline = true)]
    public string QuoteEscapedOriginal() => QuoteTextOriginal(_quotedText);

    [BenchmarkCategory("quote-escaped"), Benchmark]
    public string QuoteEscapedCreate() => QuoteTextCreate(_quotedText);

    [BenchmarkCategory("quote-blob"), Benchmark(Baseline = true)]
    public string QuoteBlobOriginal() => QuoteBlobOriginal(_blob);

    [BenchmarkCategory("quote-blob"), Benchmark]
    public string QuoteBlobCreate() => QuoteBlobCreate(_blob);

    [BenchmarkCategory("reverse-unicode"), Benchmark(Baseline = true)]
    public string ReverseUnicodeOriginal() => ReverseUnicodeOriginal(_unicodeText);

    [BenchmarkCategory("reverse-unicode"), Benchmark]
    public string ReverseUnicodeCreate() => ReverseUnicodeCreate(_unicodeText);

    private static string QuoteTextOriginal(string value) =>
        string.Concat("'", value.Replace("'", "''", StringComparison.Ordinal), "'");

    private static string QuoteTextCreate(string value)
    {
        int firstApostrophe = value.IndexOf('\'');
        if (firstApostrophe < 0)
            return string.Concat("'", value, "'");

        int apostropheCount = 1;
        for (int i = firstApostrophe + 1; i < value.Length; i++)
            if (value[i] == '\'') apostropheCount++;

        return string.Create(value.Length + apostropheCount + 2, value, static (destination, source) =>
        {
            int position = 0;
            destination[position++] = '\'';
            foreach (char c in source)
            {
                destination[position++] = c;
                if (c == '\'') destination[position++] = '\'';
            }
            destination[position] = '\'';
        });
    }

    private static string QuoteBlobOriginal(byte[] value) =>
        string.Concat("X'", Convert.ToHexString(value), "'");

    private static string QuoteBlobCreate(byte[] value) =>
        string.Create(3 + (value.Length * 2), value, static (destination, source) =>
        {
            destination[0] = 'X';
            destination[1] = '\'';
            int position = 2;
            foreach (byte b in source)
            {
                destination[position++] = HexDigits[b >> 4];
                destination[position++] = HexDigits[b & 0x0F];
            }
            destination[position] = '\'';
        });

    private static string ReverseUnicodeOriginal(string value)
    {
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(value);
        var elements = new List<string>(value.Length);
        while (enumerator.MoveNext()) elements.Add((string)enumerator.Current);
        elements.Reverse();
        return string.Concat(elements);
    }

    private static string ReverseUnicodeCreate(string value)
    {
        int[] starts = StringInfo.ParseCombiningCharacters(value);
        return string.Create(value.Length, (value, starts), static (destination, state) =>
        {
            int position = 0;
            for (int i = state.starts.Length - 1; i >= 0; i--)
            {
                int start = state.starts[i];
                int length = (i + 1 < state.starts.Length ? state.starts[i + 1] : state.value.Length) - start;
                state.value.AsSpan(start, length).CopyTo(destination[position..]);
                position += length;
            }
        });
    }
}
