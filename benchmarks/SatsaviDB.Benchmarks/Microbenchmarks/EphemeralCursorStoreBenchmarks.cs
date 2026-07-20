using BenchmarkDotNet.Attributes;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class EphemeralCursorStoreBenchmarks
{
    private readonly List<byte[]> _directRows = CreateRows();
    private readonly VdbeCursor _cursor = CreateCursor();

    [Benchmark(Baseline = true, OperationsPerInvoke = 1024)]
    public int DirectListAccess()
    {
        int total = 0;
        for (int i = 0; i < 1024; i++)
            total += _directRows[i & 15].Length;
        return total;
    }

    [Benchmark(OperationsPerInvoke = 1024)]
    public int CursorStoreListAccess()
    {
        int total = 0;
        for (int i = 0; i < 1024; i++)
            total += _cursor.EphRows![i & 15].Length;
        return total;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_cursor.EphRows is { } rows)
        {
            EphemeralRowListPool.Return(rows);
            _cursor.EphRows = null;
        }
    }

    private static VdbeCursor CreateCursor()
    {
        var cursor = new VdbeCursor();
        cursor.EphRows = EphemeralRowListPool.Rent();
        for (int i = 0; i < 16; i++)
            ((EphemeralRowList)cursor.EphRows).AddUnpooled(new byte[8 + i]);
        return cursor;
    }

    private static List<byte[]> CreateRows()
    {
        var rows = new List<byte[]>(16);
        for (int i = 0; i < 16; i++)
            rows.Add(new byte[8 + i]);
        return rows;
    }
}
