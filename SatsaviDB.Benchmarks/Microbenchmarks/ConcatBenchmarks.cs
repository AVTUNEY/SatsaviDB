using System.Text;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class ConcatBenchmarks
{
    private const int OperationCount = 1_024;
    private Mem _text;
    private Mem _integer;

    [GlobalSetup]
    public void Setup()
    {
        byte[] text = Encoding.UTF8.GetBytes("row-value-");
        _text.SetString(text, text.Length);
        _integer.SetInt64(123456789);
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int Original()
    {
        var result = new Mem();
        try
        {
            for (int i = 0; i < OperationCount; i++)
                OriginalConcat(_text, _integer, ref result);
            return result.N;
        }
        finally
        {
            result.Release();
        }
    }

    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int Optimized()
    {
        var result = new Mem();
        try
        {
            for (int i = 0; i < OperationCount; i++)
                VdbeExecutor.ConcatOp(_text, _integer, ref result);
            return result.N;
        }
        finally
        {
            result.Release();
        }
    }

    private static void OriginalConcat(Mem a, Mem b, ref Mem result)
    {
        VdbeMem.Stringify(ref a);
        VdbeMem.Stringify(ref b);
        int leftLength = a.N;
        int rightLength = b.N;
        byte[] buffer = new byte[leftLength + rightLength];
        a.Z!.AsSpan(0, leftLength).CopyTo(buffer);
        b.Z!.AsSpan(0, rightLength).CopyTo(buffer.AsSpan(leftLength));
        result.Release();
        result.Z = buffer;
        result.N = buffer.Length;
        result.Flags = MemFlags.Str | MemFlags.Term | MemFlags.Dyn;
        result.Enc = SatsaviDB.Execution.TextEncoding.Utf8;
    }
}
