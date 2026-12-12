using SatsaviDB.Execution;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SatsaviDB;

/// <summary>
/// Provides forward-only, synchronous access to rows produced by a command.
/// </summary>
/// <remarks>
/// Call <see cref="Read"/> before accessing values. A current row exists only
/// after <see cref="Read"/> returns <see langword="true"/> and ends when it is
/// called again. Typed getters and span-based blob reads are the
/// allocation-conscious path. <see cref="GetValue"/>, <see cref="GetBlob"/>,
/// <see cref="Rows"/>, and <see cref="GetSchemaTable"/> may materialize or box
/// values and allocate. Dispose the reader before reusing its command or
/// connection for another operation.
/// </remarks>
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

    /// <summary>
    /// Advances the reader to the next row.
    /// </summary>
    /// <returns><see langword="true"/> when a row is available; otherwise <see langword="false"/>.</returns>
    /// <exception cref="InvalidOperationException">The reader is closed.</exception>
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

    /// <summary>
    /// Gets field count.
    /// </summary>
    public int FieldCount => _fieldCount;

    /// <summary>
    /// Gets name.
    /// </summary>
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

    /// <summary>
    /// Gets ordinal.
    /// </summary>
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

    /// <summary>
    /// Gets data type name.
    /// </summary>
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

    /// <summary>
    /// Performs the is dbnull operation.
    /// </summary>
    public bool IsDBNull(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.GetColumnType(ordinal) == ColumnType.Null;
    }

    /// <summary>
    /// Gets column type.
    /// </summary>
    public ColumnType GetColumnType(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.GetColumnType(ordinal);
    }

    /// <summary>
    /// Gets the boxed or materialized value at the specified ordinal.
    /// </summary>
    /// <remarks>This convenience API may allocate. Prefer typed getters for repeated reads.</remarks>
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

    /// <summary>
    /// Gets int64.
    /// </summary>
    public long GetInt64(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt64(ordinal);
    }
    /// <summary>
    /// Gets int32.
    /// </summary>
    public int GetInt32(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt(ordinal);
    }
    /// <summary>
    /// Gets double.
    /// </summary>
    public double GetDouble(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnDouble(ordinal);
    }
    /// <summary>
    /// Gets string.
    /// </summary>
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
    /// <summary>
    /// Gets the current value as a zero-copy UTF-8 span.
    /// </summary>
    /// <remarks>
    /// The returned span is valid only until the next call to <see cref="Read"/>,
    /// until this reader is disposed, or until its command is executed again.
    /// Copy it when the bytes must outlive the current row.
    /// </remarks>
    public ReadOnlySpan<byte> GetUtf8Span(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnUtf8Span(ordinal);
    }
    /// <summary>
    /// Gets the UTF-8 byte length of the current value.
    /// </summary>
    public int GetUtf8ByteCount(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnUtf8Span(ordinal).Length;
    }
    /// <summary>
    /// Copies the current value's UTF-8 bytes into caller-provided storage.
    /// </summary>
    public int GetUtf8Bytes(int ordinal, Span<byte> destination)
        => GetUtf8Bytes(ordinal, 0, destination);
    /// <summary>
    /// Copies the current value's UTF-8 bytes from an offset into caller-provided storage.
    /// </summary>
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
    /// <summary>
    /// Gets a newly materialized blob value.
    /// </summary>
    /// <remarks>Use <see cref="GetBytes(int, Span{byte})"/> to read into caller-owned storage without allocating.</remarks>
    public byte[]? GetBlob(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnBlob(ordinal);
    }
    /// <summary>
    /// Gets blob length.
    /// </summary>
    public int GetBlobLength(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnBytes(ordinal);
    }
    /// <summary>
    /// Copies the current blob value into caller-provided storage.
    /// </summary>
    /// <remarks>The steady-state operation does not allocate managed memory.</remarks>
    public int GetBytes(int ordinal, Span<byte> destination)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.CopyColumnBytes(ordinal, 0, destination);
    }
    /// <summary>
    /// Copies the current blob value from an offset into caller-provided storage.
    /// </summary>
    /// <remarks>The steady-state operation does not allocate managed memory.</remarks>
    public int GetBytes(int ordinal, int sourceOffset, Span<byte> destination)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.CopyColumnBytes(ordinal, sourceOffset, destination);
    }
    /// <summary>
    /// Gets boolean.
    /// </summary>
    public bool GetBoolean(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return _stmt.ColumnInt64(ordinal) != 0;
    }
    /// <summary>
    /// Gets float.
    /// </summary>
    public float GetFloat(int ordinal)
    {
        ValidateValueOrdinal(ordinal);
        return (float)_stmt.ColumnDouble(ordinal);
    }

    /// <summary>
    /// Gets indexed value.
    /// </summary>
    public object? this[int ordinal] => GetValue(ordinal);
    /// <summary>
    /// Gets indexed value.
    /// </summary>
    public object? this[string name] => GetValue(GetOrdinal(name));

    /// <summary>
    /// Gets values.
    /// </summary>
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

    /// <summary>
    /// Gets has rows.
    /// </summary>
    public bool HasRows => !_done || _hasRow;
    /// <summary>
    /// Gets is closed.
    /// </summary>
    public bool IsClosed => !_open;

    /// <summary>
    /// Enumerates the remaining rows as materialized dictionaries.
    /// </summary>
    /// <remarks>Each yielded row allocates a dictionary and may box or materialize its values.</remarks>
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

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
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

    /// <summary>
    /// Materializes schema metadata in a new data table.
    /// </summary>
    /// <remarks>
    /// This method allocates a <see cref="DataTable"/> and its rows. The
    /// framework DataTable implementation uses reflection-based metadata and is
    /// therefore not supported in trimmed or NativeAOT applications.
    /// </remarks>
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
