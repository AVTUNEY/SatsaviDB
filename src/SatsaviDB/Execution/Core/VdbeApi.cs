using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed class SatsaviStatement : IDisposable
{
    private Vdbe _v;
    private readonly VdbeExecutor _exec;
    private TextDecodeCache? _textDecodeCache;
    private bool _disposed;

    internal Vdbe InternalVdbe => Live;

    private Vdbe Live
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _v;
        }
    }

    public SatsaviStatement(Vdbe v)
    {
        _v = v;
        _exec = new VdbeExecutor(v);
    }

    internal void Rebind(Vdbe v)
    {
        if (!_disposed)
            ReleaseResources();
        _v = v;
        _exec.Rebind(v);
        _disposed = false;
    }

    public StepResult Step()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_v.ChangesSchema)
            return _exec.Step();
        return StepSchemaChange();
    }

    private StepResult StepSchemaChange()
    {
        var connection = _v.Db as SatsaviConnection;
        StepResult result;
        try
        {
            result = _exec.Step();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            connection?.RestoreSchemaAfterFailedDdl();
            throw;
        }

        if (result == StepResult.Error)
            connection?.RestoreSchemaAfterFailedDdl();
        else if (result == StepResult.Done)
            connection?.NoteSchemaChanged();
        return result;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EndReadTransactionIfNeeded();
        _exec.ResetExecution();
    }

    internal void ResetNestedExecution() => _exec.ResetExecution();

    internal void ResetForNextEvaluation()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EndReadTransactionIfNeeded();
        _exec.ResetForNextEvaluation();
    }

    internal void ResetNestedEvaluation() => _exec.ResetForNextEvaluation();

    internal void RetainBuildStructures() => _exec.RetainBuildStructures();

    public void FinalizeStatement() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseResources();
        Detach();
    }

    internal void PrepareForPoolStorage()
    {
        if (!_disposed)
            ReleaseResources();
        _disposed = true;
        Detach();
    }

    private void Detach()
    {
        _v = Vdbe.Detached;
        _exec.Detach();
    }

    private void ReleaseResources()
    {
        EndReadTransactionIfNeeded();
        _exec.ReleaseStatementResources();
    }

    private void EndReadTransactionIfNeeded()
    {
        if (_v.Db is SatsaviConnection { InExplicitTransaction: true })
            return;
        if (_v.Btree?.TxnState() == (int)TransactionStatePublic.Read)
            _v.Btree.Commit();
        _v.Btree?.ReleaseIdleReadSnapshot();
        if (!_v.NoAutoCommit && _v.Db is SatsaviConnection connection)
            connection.EndAttachedReadTransactions();
    }

    public void BindNull(int index)
    {
        if (TryVarSlot(index, out int s)) _v.AVar[s].SetNull();
    }

    public void BindInt64(int index, long value)
    {
        if (TryVarSlot(index, out int s)) _v.AVar[s].SetInt64(value);
    }

    public void BindInt(int index, int value) => BindInt64(index, value);

    public void BindDouble(int index, double value)
    {
        if (TryVarSlot(index, out int s)) _v.AVar[s].SetDouble(value);
    }

    public void BindText(int index, string? value)
    {
        if (!TryVarSlot(index, out int s)) return;
        if (value == null) { _v.AVar[s].SetNull(); return; }
        int byteCount = Encoding.UTF8.GetByteCount(value);
        Encoding.UTF8.GetBytes(value, _v.AVar[s].PrepareTextWrite(byteCount));
    }

    public void BindBlob(int index, byte[]? value)
    {
        if (!TryVarSlot(index, out int s)) return;
        if (value == null) { _v.AVar[s].SetNull(); return; }
        _v.AVar[s].SetBlob(value, value.Length);
    }

    private bool TryVarSlot(int index, out int slot)
    {
        int i = index - 1;
        if (i >= 0 && i < Live.AVar.Length) { slot = i; return true; }
        slot = -1; return false;
    }

    public int ColumnCount => Live.NResColumn;

    public string? ColumnName(int col)
    {
        Vdbe program = Live;
        if (program.AColName == null || col < 0 || col >= program.NResColumn) return null;
        var m = program.AColName[col];
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return null;
    }

    private bool TryColSlot(int col, out int slot)
    {
        var row = Live.PResultRow;
        if (row != null && (uint)col < (uint)row.Length) { slot = col; return true; }
        slot = -1; return false;
    }

    public object? ColumnValue(int col)
    {
        if (!TryColSlot(col, out int slot))
            return null;

        ref var value = ref _v.PResultRow![slot];
        if ((value.Flags & MemFlags.Null) != 0) return null;
        if ((value.Flags & MemFlags.IntReal) != 0) return (double)value.I;
        if ((value.Flags & MemFlags.Int) != 0) return BoxedInt64Cache.Box(value.I);
        if ((value.Flags & MemFlags.Real) != 0) return value.R;
        if ((value.Flags & MemFlags.Str) != 0)
            return value.Z != null ? DecodeColumnText(in value) : string.Empty;
        if ((value.Flags & MemFlags.Blob) != 0)
            return value.Z != null ? value.Z[..value.N] : Array.Empty<byte>();
        return null;
    }

    public long ColumnInt64(int col)
    {
        if (!TryColSlot(col, out int s)) return 0;
        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return (long)m.R;
        if (VdbeMem.ToInteger(m, out long v)) return v;
        return 0;
    }

    public int ColumnInt(int col) => (int)ColumnInt64(col);

    public double ColumnDouble(int col)
    {
        if (!TryColSlot(col, out int s)) return 0.0;
        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        if (VdbeMem.ToReal(m, out double v)) return v;
        return 0.0;
    }

    public string? ColumnText(int col)
    {
        if (!TryColSlot(col, out int s)) return null;
        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & MemFlags.Null) != 0) return null;
        if ((m.Flags & MemFlags.IntReal) != 0)
            return ((double)m.I).ToString("0.0##############", CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Int) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return VdbeMem.FormatDouble(m.R);
        VdbeMem.Stringify(ref m);
        return m.Z != null ? DecodeColumnText(in m) : string.Empty;
    }

    private string DecodeColumnText(in Mem m)
    {
        var bytes = m.Z!;
        if (m.N > 64)
            return Encoding.UTF8.GetString(bytes, 0, m.N);

        return (_textDecodeCache ??= new TextDecodeCache()).GetOrCreate(bytes, m.N);
    }

    public byte[]? ColumnBlob(int col)
    {
        if (!TryColSlot(col, out int s)) return null;
        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & MemFlags.Null) != 0) return null;
        return m.Z?[..m.N];
    }

    public ReadOnlySpan<byte> ColumnUtf8Span(int col)
    {
        if (!TryColSlot(col, out int slot))
            return ReadOnlySpan<byte>.Empty;

        ref var value = ref _v.PResultRow![slot];
        if ((value.Flags & MemFlags.Null) != 0)
            return ReadOnlySpan<byte>.Empty;
        if ((value.Flags & MemFlags.Str) == 0)
            VdbeMem.Stringify(ref value);
        return value.Z is { } bytes
            ? bytes.AsSpan(0, value.N)
            : ReadOnlySpan<byte>.Empty;
    }

    public int CopyColumnBytes(int col, int sourceOffset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceOffset);
        if (!TryColSlot(col, out int s)) return 0;

        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & MemFlags.Null) != 0 || m.Z == null || sourceOffset >= m.N)
            return 0;

        int count = Math.Min(destination.Length, m.N - sourceOffset);
        m.Z.AsSpan(sourceOffset, count).CopyTo(destination);
        return count;
    }

    public int ColumnBytes(int col)
    {
        if (!TryColSlot(col, out int s)) return 0;
        return _v.PResultRow![s].N;
    }

    public ColumnType GetColumnType(int col)
    {
        if (!TryColSlot(col, out int s)) return ColumnType.Null;
        ref var m = ref _v.PResultRow![s];
        if ((m.Flags & MemFlags.Null) != 0) return ColumnType.Null;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return ColumnType.Integer;
        if ((m.Flags & MemFlags.Real) != 0) return ColumnType.Float;
        if ((m.Flags & MemFlags.Str) != 0) return ColumnType.Text;
        if ((m.Flags & MemFlags.Blob) != 0) return ColumnType.Blob;
        return ColumnType.Null;
    }

    public Vdbe Vdbe => Live;
    public string? Sql => Live.ZSql;
    public string? ErrMsg => Live.ZErrMsg;
    public int ErrorCode => Live.Rc & 0xFF;
    public int ExtendedErrorCode => Live.Rc;
    public long Changes => Live.NChange;
    public bool ReadOnly => Live.ReadOnly;
}

internal sealed class TextDecodeCache
{
    private const int Capacity = 512;
    private readonly int[] _seenHashes = new int[Capacity];
    private readonly byte[] _seenCounts = new byte[Capacity];
    private readonly int[] _hashes = new int[Capacity];
    private readonly int[] _lengths = new int[Capacity];
    private readonly byte[][] _keys = new byte[Capacity][];
    private readonly string[] _values = new string[Capacity];

    public string GetOrCreate(byte[] bytes, int length)
    {
        int hash = Hash(bytes, length);
        int slot = hash & (Capacity - 1);

        var key = _keys[slot];
        if (key != null &&
            _hashes[slot] == hash &&
            _lengths[slot] == length &&
            key.AsSpan().SequenceEqual(bytes.AsSpan(0, length)))
        {
            return _values[slot];
        }

        string value = Encoding.UTF8.GetString(bytes, 0, length);
        if (ShouldAdmit(hash))
        {
            var keyCopy = new byte[length];
            bytes.AsSpan(0, length).CopyTo(keyCopy);
            _hashes[slot] = hash;
            _lengths[slot] = length;
            _keys[slot] = keyCopy;
            _values[slot] = value;
        }

        return value;
    }

    private bool ShouldAdmit(int hash)
    {
        int slot = (hash * 31) & (Capacity - 1);
        if (_seenHashes[slot] == hash)
        {
            if (_seenCounts[slot] < byte.MaxValue)
                _seenCounts[slot]++;
            return _seenCounts[slot] >= 2;
        }

        _seenHashes[slot] = hash;
        _seenCounts[slot] = 1;
        return false;
    }

    private static int Hash(byte[] bytes, int length)
    {
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < length; i++)
                hash = hash * 31 + bytes[i];
            return hash;
        }
    }
}

internal static class BoxedInt64Cache
{
    private const int Minimum = -1;
    private const int Maximum = 1024;
    private static readonly object[] Values = CreateValues();

    public static object Box(long value)
        => value is >= Minimum and <= Maximum
            ? Values[(int)value - Minimum]
            : value;

    private static object[] CreateValues()
    {
        var values = new object[Maximum - Minimum + 1];
        for (int value = Minimum; value <= Maximum; value++)
            values[value - Minimum] = (long)value;
        return values;
    }
}
