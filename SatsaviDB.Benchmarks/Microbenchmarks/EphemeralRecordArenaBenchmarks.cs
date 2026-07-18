using System.Buffers;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class EphemeralRecordArenaBenchmarks
{
    [Params(100, 6000)]
    public int RowCount { get; set; }

    [Params(32)]
    public int RecordSize { get; set; }

    [Benchmark(Baseline = true)]
    public int IndividualPooledArrays()
    {
        List<byte[]> rows = EphemeralRowListPool.Rent();
        try
        {
            for (int i = 0; i < RowCount; i++)
            {
                byte[] record = ArrayPool<byte>.Shared.Rent(RecordSize);
                record[0] = (byte)i;
                ((EphemeralRowList)rows).AddPooled(record);
            }
            return rows.Count;
        }
        finally
        {
            EphemeralRowListPool.Return(rows);
        }
    }

    [Benchmark]
    public int ChunkedArena()
    {
        EphemeralRecordArena arena = EphemeralRecordArenaPool.Rent();
        try
        {
            for (int i = 0; i < RowCount; i++)
            {
                EphemeralRecordSlice record = arena.Allocate(RecordSize);
                record.WritableSpan[0] = (byte)i;
                arena.Commit(record);
            }
            return arena.Count;
        }
        finally
        {
            EphemeralRecordArenaPool.Return(arena);
        }
    }
}
