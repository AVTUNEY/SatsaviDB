using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using SatsaviDB.Compiler;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class LinqAlternativeBenchmarks
{
    private byte[] _blobKey = null!;
    private string _ftsText = null!;
    private DatabaseSchema _schema = null!;

    [Params(32, 256, 4096)]
    public int Size { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _blobKey = new byte[Size];
        Random.Shared.NextBytes(_blobKey);
        var text = new StringBuilder(Size + 32);
        while (text.Length < Size)
            text.Append("database indexing allocations predictable latency ");
        _ftsText = text.ToString(0, Size);

        _schema = new DatabaseSchema();
        for (int i = 0; i < 16; i++)
        {
            _schema.AddTrigger(new TriggerInfo
            {
                Name = $"trigger_{i}",
                Table = "items",
                Event = i == 15 ? TriggerEvent.Update : TriggerEvent.Insert,
                Timing = TriggerTiming.After
            });
        }
    }

    [BenchmarkCategory("array-clone"), Benchmark(Baseline = true)]
    public byte[] ArrayCloneLinq() => _blobKey.ToArray();

    [BenchmarkCategory("array-clone"), Benchmark]
    public byte[] ArrayCloneSpan() => _blobKey.AsSpan().ToArray();

    [BenchmarkCategory("trigger-any"), Benchmark(Baseline = true)]
    public bool TriggerAnyLinq() =>
        _schema.TriggersForTable("items", TriggerEvent.Update, TriggerTiming.After).Any();

    [BenchmarkCategory("trigger-any"), Benchmark]
    public bool TriggerAnyLoop() =>
        _schema.HasTriggerForTable("items", TriggerEvent.Update, TriggerTiming.After);

    [BenchmarkCategory("fts-tokenize"), Benchmark(Baseline = true)]
    public string FtsTokenizeLinq() => string.Join(" ",
        FtsIndex.Tokenize(_ftsText).Select(static token => FtsIndex.PorterStem(token)));

    [BenchmarkCategory("fts-tokenize"), Benchmark]
    public string FtsTokenizeLoop()
    {
        var builder = new StringBuilder(_ftsText.Length);
        bool first = true;
        foreach (string token in FtsIndex.Tokenize(_ftsText))
        {
            if (!first) builder.Append(' ');
            builder.Append(FtsIndex.PorterStem(token));
            first = false;
        }
        return builder.ToString();
    }
}
