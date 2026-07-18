using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class JsonTableCursorBenchmarks
{
    private readonly record struct MaterializedRow(
        int Key, long Value, int Id, string FullKey, string Path);

    private string _json = null!;

    [Params(false, true)]
    public bool LimitOne { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var builder = new StringBuilder(8_192);
        builder.Append('[');
        for (int i = 0; i < 1_024; i++)
        {
            if (i != 0) builder.Append(',');
            builder.Append(i);
        }
        builder.Append(']');
        _json = builder.ToString();
    }

    [Benchmark(Baseline = true)]
    public long MaterializedBaseline()
    {
        using JsonDocument document = JsonDocument.Parse(_json);
        var rows = new List<MaterializedRow>(document.RootElement.GetArrayLength());
        int id = 0;
        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            int key = id;
            rows.Add(new MaterializedRow(key, element.GetInt64(), ++id,
                $"$[{key}]", "$"));
        }

        if (LimitOne)
            return rows.Count == 0 ? 0 : rows[0].Value;

        long total = 0;
        for (int i = 0; i < rows.Count; i++) total += rows[i].Value;
        return total;
    }

    [Benchmark]
    public long Streaming()
    {
        using var state = new JsonTableCursorState();
        if (!state.TryOpen(_json, "$", isTree: false) || !state.Rewind())
            return 0;

        long total = 0;
        do
        {
            total += state.CurrentValue.GetInt64();
            if (LimitOne) break;
        }
        while (state.MoveNext());
        return total;
    }
}
