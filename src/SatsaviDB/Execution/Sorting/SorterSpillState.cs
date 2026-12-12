using System.Buffers.Binary;
using SatsaviDB.Diagnostics;

namespace SatsaviDB.Execution;

internal sealed class SorterSpillState : IDisposable
{
    private const int MemHeaderSize = 28;
    private const MemFlags OwnershipFlags = MemFlags.Dyn | MemFlags.Static | MemFlags.Ephem;

    private readonly SorterState _owner;
    private readonly int _stride;
    private readonly List<SpillRun> _runs = [];
    private FileStream? _merged;
    private PriorityQueue<SpillRun, SpillRun>? _mergeQueue;
    private SpillRun? _streamingCurrentRun;
    private long[]? _rowOffsets;
    private Mem[]? _loadedRow;
    private int _loadedRowIndex = -1;
    private bool _disposed;

    internal int TotalRunCount { get; private set; }

    internal SorterSpillState(SorterState owner, int stride)
    {
        _owner = owner;
        _stride = stride;
    }

    internal bool IsMerged => _merged != null || _mergeQueue != null;

    internal void AddRun(Mem[] rows, int[] sortedIndices, int rowCount)
    {
        ThrowIfDisposed();
        var run = new SpillRun(CreateTemporaryStream(randomAccess: false), rowCount, _stride, _runs.Count);
        try
        {
            for (int i = 0; i < rowCount; i++)
            {
                int rowIndex = sortedIndices[i];
                WriteRow(run.Stream, rows.AsSpan(rowIndex * _stride, _stride));
            }
            run.Stream.Flush();
            BenchmarkDiagnostics.RecordSorterRun(run.Stream.Length);
            run.Stream.Position = 0;
            _runs.Add(run);
            TotalRunCount++;
        }
        catch
        {
            run.Dispose();
            throw;
        }
    }

    internal void CompleteMerge(int totalRows, bool materializeOutput)
    {
        ThrowIfDisposed();
        if (IsMerged)
            return;

        if (!materializeOutput)
        {
            BeginStreamingMerge();
            return;
        }

        FileStream merged = CreateTemporaryStream(randomAccess: true);
        long[] offsets = new long[totalRows];
        var queue = new PriorityQueue<SpillRun, SpillRun>(
            _runs.Count,
            new SpillRunComparer(_owner));
        try
        {
            foreach (SpillRun run in _runs)
            {
                if (run.MoveNext())
                    queue.Enqueue(run, run);
            }

            int outputRow = 0;
            while (queue.TryDequeue(out SpillRun? run, out _))
            {
                offsets[outputRow++] = merged.Position;
                WriteRow(merged, run.CurrentRow);
                if (run.MoveNext())
                    queue.Enqueue(run, run);
            }

            if (outputRow != totalRows)
                throw new InvalidDataException(
                    $"External sorter merged {outputRow} rows; expected {totalRows}.");

            merged.Flush();
            merged.Position = 0;
            _merged = merged;
            _rowOffsets = offsets;
            _loadedRow = new Mem[_stride];
        }
        catch
        {
            merged.Dispose();
            throw;
        }
        finally
        {
            foreach (SpillRun run in _runs)
                run.Dispose();
            _runs.Clear();
        }
    }

    internal Span<Mem> ReadRow(int rowIndex)
    {
        ThrowIfDisposed();
        if (_mergeQueue != null)
            return ReadStreamingRow(rowIndex);
        if (_merged == null || _rowOffsets == null || _loadedRow == null)
            throw new InvalidOperationException("External sort has not completed its merge.");
        if ((uint)rowIndex >= (uint)_rowOffsets.Length)
            throw new ArgumentOutOfRangeException(nameof(rowIndex));

        if (_loadedRowIndex != rowIndex)
        {
            long offset = _rowOffsets[rowIndex];
            if (_merged.Position != offset)
                _merged.Position = offset;
            ReadRow(_merged, _loadedRow);
            _loadedRowIndex = rowIndex;
        }
        return _loadedRow;
    }

    private void BeginStreamingMerge()
    {
        var queue = new PriorityQueue<SpillRun, SpillRun>(
            _runs.Count,
            new SpillRunComparer(_owner));
        try
        {
            foreach (SpillRun run in _runs)
            {
                if (run.MoveNext())
                    queue.Enqueue(run, run);
            }
            _mergeQueue = queue;
        }
        catch
        {
            foreach (SpillRun run in _runs)
                run.Dispose();
            throw;
        }
    }

    private Span<Mem> ReadStreamingRow(int rowIndex)
    {
        if (_mergeQueue == null)
            throw new InvalidOperationException("External streaming merge is not initialized.");
        if (rowIndex == _loadedRowIndex && _streamingCurrentRun != null)
            return _streamingCurrentRun.CurrentRow;
        if (rowIndex < _loadedRowIndex)
            throw new InvalidOperationException(
                "Streaming external-sort rows must be read in ascending order.");

        while (_loadedRowIndex < rowIndex)
        {
            if (_streamingCurrentRun != null)
            {
                if (_streamingCurrentRun.MoveNext())
                    _mergeQueue.Enqueue(_streamingCurrentRun, _streamingCurrentRun);
                else
                    _streamingCurrentRun.Dispose();
            }

            if (!_mergeQueue.TryDequeue(out SpillRun? run, out _))
                throw new InvalidDataException("External sorter produced fewer rows than expected.");
            _streamingCurrentRun = run;
            _loadedRowIndex++;
        }
        return _streamingCurrentRun!.CurrentRow;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (SpillRun run in _runs)
            run.Dispose();
        _runs.Clear();
        _merged?.Dispose();
        _merged = null;
        _mergeQueue = null;
        _streamingCurrentRun = null;
        _rowOffsets = null;
        if (_loadedRow != null)
        {
            for (int i = 0; i < _loadedRow.Length; i++)
                _loadedRow[i].Release();
            _loadedRow = null;
        }
    }

    private static FileStream CreateTemporaryStream(bool randomAccess)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"satsavidb-sort-{Guid.NewGuid():N}.tmp");
        bool hidesOpenFiles = !OperatingSystem.IsWindows();
        FileOptions options = (hidesOpenFiles ? FileOptions.None : FileOptions.DeleteOnClose) |
            (randomAccess ? FileOptions.RandomAccess : FileOptions.SequentialScan);
        var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete,
            64 * 1024,
            options);
        if (hidesOpenFiles)
            File.Delete(path);
        return stream;
    }

    private static void WriteRow(FileStream stream, ReadOnlySpan<Mem> row)
    {
        for (int i = 0; i < row.Length; i++)
            WriteMem(stream, in row[i]);
    }

    private static void ReadRow(FileStream stream, Mem[] row)
    {
        for (int i = 0; i < row.Length; i++)
            ReadMem(stream, ref row[i]);
    }

    private static void WriteMem(FileStream stream, in Mem value)
    {
        int payloadLength = value.Z == null ? 0 : Math.Max(value.N, 0);
        Span<byte> header = stackalloc byte[MemHeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(
            header,
            (ushort)(value.Flags & ~OwnershipFlags));
        header[2] = value.Enc;
        header[3] = value.ESubtype;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], value.NZero);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], value.I);
        BinaryPrimitives.WriteInt64LittleEndian(
            header[16..],
            BitConverter.DoubleToInt64Bits(value.R));
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], payloadLength);
        stream.Write(header);
        BenchmarkDiagnostics.RecordTemporaryWrite(MemHeaderSize);
        if (payloadLength > 0)
        {
            stream.Write(value.Z!.AsSpan(0, payloadLength));
            BenchmarkDiagnostics.RecordTemporaryWrite(payloadLength);
        }
    }

    private static void ReadMem(FileStream stream, ref Mem value)
    {
        Span<byte> header = stackalloc byte[MemHeaderSize];
        stream.ReadExactly(header);
        BenchmarkDiagnostics.RecordTemporaryRead(MemHeaderSize);
        MemFlags flags = (MemFlags)BinaryPrimitives.ReadUInt16LittleEndian(header);
        byte encoding = header[2];
        byte subtype = header[3];
        int zeroCount = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        long integer = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        double real = BitConverter.Int64BitsToDouble(
            BinaryPrimitives.ReadInt64LittleEndian(header[16..]));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        if (payloadLength < 0)
            throw new InvalidDataException("External sorter encountered a negative payload length.");

        if (payloadLength > 0)
        {
            Span<byte> destination = value.PrepareBlobWrite(payloadLength);
            stream.ReadExactly(destination);
            BenchmarkDiagnostics.RecordTemporaryRead(payloadLength);
            value.Flags = (flags & ~(MemFlags.Static | MemFlags.Ephem)) | MemFlags.Dyn;
        }
        else
        {
            value.Release();
            value.Flags = flags & ~(MemFlags.Dyn | MemFlags.Static | MemFlags.Ephem);
            value.Z = null;
            value.N = 0;
        }
        value.I = integer;
        value.R = real;
        value.NZero = zeroCount;
        value.Enc = encoding;
        value.ESubtype = subtype;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class SpillRun : IDisposable
    {
        private readonly Mem[] _currentRow;
        private int _remaining;

        internal SpillRun(FileStream stream, int rowCount, int stride, int ordinal)
        {
            Ordinal = ordinal;
            Stream = stream;
            _remaining = rowCount;
            _currentRow = new Mem[stride];
        }

        internal int Ordinal { get; }
        internal FileStream Stream { get; }
        internal Span<Mem> CurrentRow => _currentRow;

        internal bool MoveNext()
        {
            if (_remaining == 0)
                return false;
            ReadRow(Stream, _currentRow);
            _remaining--;
            return true;
        }

        public void Dispose()
        {
            for (int i = 0; i < _currentRow.Length; i++)
                _currentRow[i].Release();
            Stream.Dispose();
        }
    }

    private sealed class SpillRunComparer : IComparer<SpillRun>
    {
        private readonly SorterState _owner;

        internal SpillRunComparer(SorterState owner) => _owner = owner;

        public int Compare(SpillRun? left, SpillRun? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left == null) return -1;
            if (right == null) return 1;
            int order = _owner.CompareRows(left.CurrentRow, right.CurrentRow);
            return order != 0 ? order : left.Ordinal.CompareTo(right.Ordinal);
        }
    }
}
