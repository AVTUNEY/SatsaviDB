using System.Text;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class PatternKernelBenchmarks
{
    private const int OperationCount = 1_024;
    private byte[][] _patterns = null!;
    private byte[][] _texts = null!;

    [GlobalSetup]
    public void Setup()
    {
        PatternMatchCache.Clear();
        _patterns = new byte[OperationCount][];
        _texts = new byte[OperationCount][];
        for (int i = 0; i < OperationCount; i++)
        {
            _patterns[i] = Encoding.UTF8.GetBytes("%prefix%MIX_D%suffix%");
            _texts[i] = Encoding.UTF8.GetBytes($"row-{i:D6}-prefix-value-MIXED-suffix-{i % 31:D2}");
        }
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int OriginalDecodeAndGlobalCache()
    {
        int matches = 0;
        for (int i = 0; i < OperationCount; i++)
        {
            string pattern = Encoding.UTF8.GetString(_patterns[i]);
            string text = Encoding.UTF8.GetString(_texts[i]);
            if (!PatternMatchCache.TryGetLike(pattern, text, out bool result))
            {
                result = OriginalLike(pattern, 0, text, 0);
                PatternMatchCache.CacheLike(pattern, text, result);
            }
            if (result) matches++;
        }
        return matches;
    }

    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int Utf8Iterative()
    {
        int matches = 0;
        for (int i = 0; i < OperationCount; i++)
            if (SatsaviUtil.Like(_patterns[i], _texts[i])) matches++;
        return matches;
    }

    private static bool OriginalLike(string pattern, int patternIndex, string text, int textIndex)
    {
        while (patternIndex < pattern.Length)
        {
            char current = pattern[patternIndex];
            if (current == '%')
            {
                while (patternIndex < pattern.Length && pattern[patternIndex] == '%') patternIndex++;
                if (patternIndex == pattern.Length) return true;
                for (int i = textIndex; i <= text.Length; i++)
                    if (OriginalLike(pattern, patternIndex, text, i)) return true;
                return false;
            }
            if (current == '_')
            {
                if (textIndex >= text.Length) return false;
                patternIndex++;
                textIndex++;
                continue;
            }
            if (textIndex >= text.Length ||
                char.ToUpperInvariant(current) != char.ToUpperInvariant(text[textIndex]))
                return false;
            patternIndex++;
            textIndex++;
        }
        return textIndex == text.Length;
    }
}
