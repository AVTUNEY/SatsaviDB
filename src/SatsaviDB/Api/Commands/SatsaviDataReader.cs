using SatsaviDB.Execution;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SatsaviDB;

public sealed class SatsaviDataReader : IDisposable
{
    private SatsaviStatement _stmt;
    private bool _open;
    private bool _hasRow;
    private bool _onRow;
    private bool _done;
    private int _fieldCount;
    private int _readableFieldCount;
    private int _rowVersion;
    private string?[]? _nameCache;
    private string?[]? _stringCache;
    private int[]? _stringCacheVersions;
    private object?[]? _valueCache;
    private int[]? _valueCacheVersions;
    private Action? _releaseOperation;

    internal SatsaviDataReader(SatsaviStatement stmt, Action releaseOperation)
    {
        _stmt = stmt;
        _releaseOperation = releaseOperation;
        _fieldCount = stmt.ColumnCount;
        _open = true;
        Advance();
    }

    internal void Rebind(SatsaviStatement stmt, Action releaseOperation)
    {
        ClearCachedReferences();
        ClearNameCache();
        _stmt = stmt;
        _releaseOperation = releaseOperation;
        _fieldCount = stmt.ColumnCount;
        _open = true;
        _hasRow = false;
        _onRow = false;
        _readableFieldCount = 0;
        _done = false;
        Advance();
    }

    public bool Read()
    {
        SatsaviApiGuard.ThrowIfReaderClosed(_open);
        _onRow = false;
        _readableFieldCount = 0;
        if (_done) return false;

        if (_hasRow)
        {
            _hasRow = false;
            _onRow = true;
            _readableFieldCount = _fieldCount;
            return true;
        }

        var result = _stmt.Step();
        if (result == StepResult.Row)
        {
            InvalidateRowCaches();
            _onRow = true;
            _readableFieldCount = _fieldCount;
            return true;
        }

        if (result == StepResult.Error)
        {
            _done = true;
            ClearCachedReferences();
            ReleaseOperation();
            throw new SatsaviException(
                _stmt.ErrMsg ?? "Error executing statement.",
                _stmt.ErrorCode,
                _stmt.ExtendedErrorCode);
        }

        _done = true;
        ClearCachedReferences();
        ReleaseOperation();
        return false;
    }

    private void Advance()
    {
        var result = _stmt.Step();
        if (result == StepResult.Error)
        {
            _done = true;
            var error = new SatsaviException(
                _stmt.ErrMsg ?? "Error executing statement.",
                _stmt.ErrorCode,
                _stmt.ExtendedErrorCode);
            ClearCachedReferences();
            ReleaseOperation();
            throw error;
        }
        _hasRow = result == StepResult.Row;
        if (!_hasRow)
        {
            _done = true;
            ClearCachedReferences();
            ReleaseOperation();
        }
        else InvalidateRowCaches();
    }

    public int FieldCount => _fieldCount;

    public string GetName(int ordinal)
    {
        SatsaviApiGuard.ValidateReaderOrdinal(_open, ordinal, _fieldCount);
        if (_nameCache == null || _nameCache.Length != _fieldCount)
            _nameCache = new string?[_fieldCount];

        var cached = _nameCache[ordinal];
        if (cached != null)
            return cached;

        cached = _stmt.ColumnName(ordinal) ?? $"col{ordinal}";
        _nameCache[ordinal] = cached;
        return cached;
    }

    public int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        SatsaviApiGuard.ThrowIfReaderClosed(_open);
        for (int i = 0; i < _fieldCount; i++)
            if (string.Equals(GetName(i), name, StringComparison.Ordinal))
                return i;
        for (int i = 0; i < _fieldCount; i++)
            if (string.Equals(GetName(i), name, StringComparison.OrdinalIgnoreCase))
                return i;
        throw new IndexOutOfRangeException($"Column '{name}' not found.");
    }

    public string GetDataTypeName(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.GetColumnType(ordinal) switch
        {
            ColumnType.Integer => "INTEGER",
            ColumnType.Float => "REAL",
            ColumnType.Text => "TEXT",
            ColumnType.Blob => "BLOB",
            _ => "NULL",
        };
    }

    public bool IsDBNull(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.GetColumnType(ordinal) == ColumnType.Null;
    }

    public ColumnType GetColumnType(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.GetColumnType(ordinal);
    }

    public object? GetValue(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        EnsureValueCache();
        if (_valueCacheVersions![ordinal] == _rowVersion)
            return _valueCache![ordinal];

        object? value = _stmt.ColumnValue(ordinal);

        _valueCache![ordinal] = value;
        _valueCacheVersions![ordinal] = _rowVersion;
        return value;
    }

    public long GetInt64(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt64(ordinal);
    }
    public int GetInt32(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt(ordinal);
    }
    public double GetDouble(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnDouble(ordinal);
    }
    public string? GetString(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        EnsureStringCache();
        if (_stringCacheVersions![ordinal] == _rowVersion)
            return _stringCache![ordinal];

        var result = _stmt.ColumnText(ordinal);
        _stringCache![ordinal] = result;
        _stringCacheVersions![ordinal] = _rowVersion;

        return result;
    }
    public ReadOnlySpan<byte> GetUtf8Span(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnUtf8Span(ordinal);
    }
    public int GetUtf8ByteCount(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnUtf8Span(ordinal).Length;
    }
    public int GetUtf8Bytes(int ordinal, Span<byte> destination)
        => GetUtf8Bytes(ordinal, 0, destination);
    public int GetUtf8Bytes(int ordinal, int sourceOffset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceOffset);
        ValidateValueOrdinal(ordinal);
        ReadOnlySpan<byte> source = _stmt.ColumnUtf8Span(ordinal);
        if (sourceOffset >= source.Length)
            return 0;
        int count = Math.Min(destination.Length, source.Length - sourceOffset);
        source.Slice(sourceOffset, count).CopyTo(destination);
        return count;
    }
    public byte[]? GetBlob(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnBlob(ordinal);
    }
    public int GetBlobLength(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnBytes(ordinal);
    }
    public int GetBytes(int ordinal, Span<byte> destination)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.CopyColumnBytes(ordinal, 0, destination);
    }
    public int GetBytes(int ordinal, int sourceOffset, Span<byte> destination)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.CopyColumnBytes(ordinal, sourceOffset, destination);
    }
    public bool GetBoolean(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt64(ordinal) != 0;
    }
    public float GetFloat(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return (float)_stmt.ColumnDouble(ordinal);
    }

    public object? this[int ordinal] => GetValue(ordinal);
    public object? this[string name] => GetValue(GetOrdinal(name));

    public int GetValues(object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        SatsaviApiGuard.ThrowIfReaderClosed(_open);
        if (!_onRow)
            SatsaviApiGuard.ValidateReaderValueAccess(_open, _onRow, 0, _fieldCount);
        int n = Math.Min(values.Length, _fieldCount);
        for (int i = 0; i < n; i++) values[i] = GetValue(i);
        return n;
    }

    public bool HasRows => !_done || _hasRow;
    public bool IsClosed => !_open;

    public IEnumerable<Dictionary<string, object?>> Rows()
    {
        while (Read())
        {
            var row = new Dictionary<string, object?>(_fieldCount, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _fieldCount; i++)
                row[GetName(i)] = GetValue(i);
            yield return row;
        }
    }

    public void Dispose()
    {
        if (!_open) return;
        _open = false;
        _onRow = false;
        _hasRow = false;
        _done = true;
        _readableFieldCount = 0;
        try
        {
            _stmt.Reset();
        }
        finally
        {
            ClearCachedReferences();
            ReleaseOperation();
        }
    }

    private void ReleaseOperation()
    {
        Interlocked.Exchange(ref _releaseOperation, null)?.Invoke();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateValueOrdinal(int ordinal)
    {
        if ((uint)ordinal >= (uint)_readableFieldCount)
            SatsaviApiGuard.ValidateReaderValueAccess(_open, _onRow, ordinal, _fieldCount);
    }

    private void InvalidateRowCaches()
    {
        _rowVersion++;
        if (_rowVersion != int.MaxValue)
            return;

        _rowVersion = 1;
        if (_stringCacheVersions != null)
            Array.Clear(_stringCacheVersions, 0, _stringCacheVersions.Length);
        if (_valueCacheVersions != null)
            Array.Clear(_valueCacheVersions, 0, _valueCacheVersions.Length);
    }

    private void EnsureStringCache()
    {
        if (_stringCache == null || _stringCache.Length != _fieldCount)
            _stringCache = new string?[_fieldCount];
        if (_stringCacheVersions == null || _stringCacheVersions.Length != _fieldCount)
            _stringCacheVersions = new int[_fieldCount];
    }

    private void EnsureValueCache()
    {
        if (_valueCache == null || _valueCache.Length != _fieldCount)
            _valueCache = new object?[_fieldCount];
        if (_valueCacheVersions == null || _valueCacheVersions.Length != _fieldCount)
            _valueCacheVersions = new int[_fieldCount];
    }

    private void ClearNameCache()
    {
        if (_nameCache == null)
            return;
        if (_nameCache.Length == _fieldCount)
            Array.Clear(_nameCache);
        else
            _nameCache = null;
    }

    private void ClearCachedReferences()
    {
        if (_stringCache != null)
            Array.Clear(_stringCache);
        if (_valueCache != null)
            Array.Clear(_valueCache);
    }

    [RequiresUnreferencedCode(
        "DataTable schema materialization uses reflection-based framework metadata.")]
    [RequiresDynamicCode(
        "DataTable schema materialization is not supported by NativeAOT.")]
    public DataTable GetSchemaTable()
    {
        SatsaviApiGuard.ThrowIfReaderClosed(_open);
        var dt = new DataTable("SchemaTable");
        dt.Columns.Add("ColumnName", typeof(string));
        dt.Columns.Add("ColumnOrdinal", typeof(int));
        dt.Columns.Add("ColumnSize", typeof(int));
        dt.Columns.Add("DataType", typeof(Type));
        dt.Columns.Add("AllowDBNull", typeof(bool));
        dt.Columns.Add("IsReadOnly", typeof(bool));
        dt.Columns.Add("IsUnique", typeof(bool));
        dt.Columns.Add("IsKey", typeof(bool));
        dt.Columns.Add("IsAutoIncrement", typeof(bool));
        dt.Columns.Add("BaseTableName", typeof(string));
        dt.Columns.Add("BaseColumnName", typeof(string));

        for (int i = 0; i < _fieldCount; i++)
        {
            var row = dt.NewRow();
            row["ColumnName"] = _stmt.ColumnName(i) ?? $"col{i}";
            row["ColumnOrdinal"] = i;
            row["ColumnSize"] = -1;
            row["DataType"] = typeof(object);
            row["AllowDBNull"] = true;
            row["IsReadOnly"] = true;
            row["IsUnique"] = false;
            row["IsKey"] = false;
            row["IsAutoIncrement"] = false;
            row["BaseTableName"] = DBNull.Value;
            row["BaseColumnName"] = _stmt.ColumnName(i) ?? $"col{i}";
            dt.Rows.Add(row);
        }
        return dt;
    }
}
