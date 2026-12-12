using System.Buffers;

namespace SatsaviDB.Infrastructure.Memory;

internal readonly struct EphemeralRecordSlice
{
    private readonly byte[] _buffer;

    internal EphemeralRecordSlice(byte[] buffer, int offset, int length)
    {
        _buffer = buffer;
        Offset = offset;
        Length = length;
    }

    internal int Offset { get; }
    internal int Length { get; }
    internal byte[] Buffer => _buffer;
    internal ReadOnlySpan<byte> Span => _buffer.AsSpan(Offset, Length);
    internal Span<byte> WritableSpan => _buffer.AsSpan(Offset, Length);
}

internal sealed class EphemeralRecordArena : IPoolable
{
    private const int DefaultChunkSize = 64 * 1024;
    private const int MaximumRetainedRecordCapacity = 131_072;
    private const int MaximumRetainedChunkCapacity = 64;

    private readonly List<byte[]> _chunks = new();
    private readonly List<EphemeralRecordSlice> _records = new();
    private byte[]? _currentChunk;
    private int _currentOffset;
    private ExecutionMemoryBudget? _memoryBudget;
    private long _reservedBytes;

    internal int Count => _records.Count;

    internal EphemeralRecordSlice Allocate(int length)
    {
        if (length <= 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        _memoryBudget?.Reserve(length, "ephemeral record");
        _reservedBytes += length;

        try
        {
            if (length > DefaultChunkSize / 2)
            {
                byte[] dedicated = ArrayPool<byte>.Shared.Rent(length);
                _chunks.Add(dedicated);
                return new EphemeralRecordSlice(dedicated, 0, length);
            }

            if (_currentChunk == null || _currentChunk.Length - _currentOffset < length)
            {
                _currentChunk = ArrayPool<byte>.Shared.Rent(DefaultChunkSize);
                _chunks.Add(_currentChunk);
                _currentOffset = 0;
            }

            var slice = new EphemeralRecordSlice(_currentChunk, _currentOffset, length);
            _currentOffset += length;
            return slice;
        }
        catch
        {
            _memoryBudget?.Release(length);
            _reservedBytes -= length;
            throw;
        }
    }

    internal void Commit(EphemeralRecordSlice record) => _records.Add(record);

    internal void DiscardLast(EphemeralRecordSlice record)
    {
        if (ReferenceEquals(record.Buffer, _currentChunk) &&
            record.Offset + record.Length == _currentOffset)
        {
            _currentOffset = record.Offset;
            ReleaseReservation(record.Length);
            return;
        }

        int lastChunkIndex = _chunks.Count - 1;
        if (record.Length > DefaultChunkSize / 2 &&
            lastChunkIndex >= 0 &&
            ReferenceEquals(_chunks[lastChunkIndex], record.Buffer))
        {
            _chunks.RemoveAt(lastChunkIndex);
            ArrayPool<byte>.Shared.Return(record.Buffer);
            ReleaseReservation(record.Length);
        }
    }

    internal ReadOnlySpan<byte> GetSpan(int index) => _records[index].Span;

    internal void ReplaceRecord(int index, EphemeralRecordSlice record) => _records[index] = record;

    internal void MoveRecord(int sourceIndex, int destinationIndex)
    {
        if (sourceIndex != destinationIndex)
            _records[destinationIndex] = _records[sourceIndex];
    }

    internal void TruncateRecords(int retainedCount)
    {
        if ((uint)retainedCount > (uint)_records.Count)
            throw new ArgumentOutOfRangeException(nameof(retainedCount));
        _records.RemoveRange(retainedCount, _records.Count - retainedCount);
    }

    public void Reset()
    {
        foreach (byte[] chunk in _chunks)
            ArrayPool<byte>.Shared.Return(chunk);
        _chunks.Clear();
        _records.Clear();
        _currentChunk = null;
        _currentOffset = 0;
        ReleaseReservation(_reservedBytes);
        _memoryBudget = null;

        if (_records.Capacity > MaximumRetainedRecordCapacity)
            _records.Capacity = 0;
        if (_chunks.Capacity > MaximumRetainedChunkCapacity)
            _chunks.Capacity = 0;
    }

    internal void AttachMemoryBudget(ExecutionMemoryBudget? budget)
    {
        if (_reservedBytes != 0 || _records.Count != 0 || _chunks.Count != 0)
            throw new InvalidOperationException("Cannot replace an ephemeral arena memory budget while records are retained.");
        _memoryBudget = budget;
    }

    private void ReleaseReservation(long bytes)
    {
        _memoryBudget?.Release(bytes);
        _reservedBytes -= bytes;
    }
}

internal static class EphemeralRecordArenaPool
{
    private static readonly ObjectPool<EphemeralRecordArena> s_pool = new(maxPoolSize: 16);

    internal static EphemeralRecordArena Rent() => s_pool.Rent();

    internal static void Return(EphemeralRecordArena? arena)
    {
        if (arena != null)
            s_pool.Return(arena);
    }
}
