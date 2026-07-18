using System.Text;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
public class SorterStateBenchmarks
{
    private byte[] _payload = null!;

    [Params(1_000, 100_000)]
    public int RowCount { get; set; }

    [Params(false, true)]
    public bool WideRows { get; set; }

    [Params(1_048_576L, long.MaxValue)]
    public long MemoryBudget { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _payload = Encoding.UTF8.GetBytes(new string('x', WideRows ? 256 : 8));
    }

    [Benchmark]
    public long SortAndConsume()
    {
        long previousBudget = GlobalConfig.Instance.ExternalSortThreshold;
        GlobalConfig.Instance.ExternalSortThreshold = MemoryBudget;
        var sorter = new SorterState { NOrderBy = 1, Desc = [false] };
        var row = new Mem[3];
        try
        {
            row[2].SetString(_payload, _payload.Length);
            for (int i = RowCount - 1; i >= 0; i--)
            {
                row[0].SetInt64(i);
                row[1].SetInt64(i * 17L);
                sorter.AddRow(row, 0, row.Length);
            }
            sorter.CompleteSort();

            long checksum = 0;
            for (int i = 0; i < sorter.RowCount; i++)
                checksum += sorter.Row(i)[1].I;
            return checksum;
        }
        finally
        {
            row[0].Release();
            row[1].Release();
            row[2].Release();
            sorter.ReleaseBuffers();
            GlobalConfig.Instance.ExternalSortThreshold = previousBudget;
        }
    }
}
