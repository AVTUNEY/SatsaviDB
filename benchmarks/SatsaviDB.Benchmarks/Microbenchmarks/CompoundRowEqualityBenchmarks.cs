using BenchmarkDotNet.Attributes;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class CompoundRowEqualityBenchmarks
{
    private readonly RowFingerprint _leftFingerprint = new(1, 2, 1);
    private readonly RowFingerprint _rightFingerprint = new(1, 2, 1);
    private readonly byte[] _left = [2, 6, 0, 32, 0, 0, 0, 0, 0, 0];
    private readonly byte[] _equal = [2, 6, 0, 32, 0, 0, 0, 0, 0, 0];
    private readonly byte[] _collision = [2, 6, 0, 32, 0, 0, 0, 0, 0, 1];

    [Params(false, true)]
    public bool ExactMatch { get; set; }

    [Benchmark(Baseline = true)]
    public bool FingerprintOnly()
        => _leftFingerprint.Equals(_rightFingerprint);

    [Benchmark]
    public bool FingerprintThenExact()
        => _leftFingerprint.Equals(_rightFingerprint) &&
           VdbeExecutor.SerializedRowsEqual(
               _left, ExactMatch ? _equal : _collision);
}
