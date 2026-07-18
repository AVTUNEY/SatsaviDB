using SatsaviDB.Execution;
using System.Data;

namespace SatsaviDB;

/// <summary>
/// Provides forward-only, synchronous access to rows produced by a command.
/// </summary>
/// <remarks>
/// Typed getters and span-based blob reads are the allocation-conscious path.
/// Object-valued and materializing helpers may allocate. Dispose the reader
/// before reusing its command or connection for another operation.
/// </remarks>
public sealed class SatsaviDataReader : IDisposable
{
    private SatsaviStatement _stmt;
    private bool _open;
    private bool _hasRow;
    private bool _done;
    private int _fieldCount;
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
        _done = false;
        Advance();
    }

    /// <summary>
    /// Advances the reader to the next row.
    /// </summary>
    /// <returns><see langword="true"/> when a row is available; otherwise <see langword="false"/>.</returns>
    public bool Read()
    {
        if (_done) return false;

        if (_hasRow)
        {
            _hasRow = false;
            return true;
        }

        var result = _stmt.Step();
        if (result == StepResult.Row)
        {
            InvalidateRowCaches();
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
            throw new SatsaviException(
                _stmt.ErrMsg ?? "Error executing statement.",
                _stmt.ErrorCode,
                _stmt.ExtendedErrorCode);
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
        for (int i = 0; i < _fieldCount; i++)
            if (string.Equals(GetName(i), name, StringComparison.OrdinalIgnoreCase))
                return i;
        throw new IndexOutOfRangeException($"Column '{name}' not found.");
    }

    /// <summary>
    /// Gets data type name.
    /// </summary>
    public string GetDataTypeName(int ordinal)
        => _stmt.GetColumnType(ordinal) switch
        {
            ColumnType.Integer => "INTEGER",
            ColumnType.Float => "REAL",
            ColumnType.Text => "TEXT",
            ColumnType.Blob => "BLOB",
            _ => "NULL",
        };

    /// <summary>
    /// Performs the is dbnull operation.
    /// </summary>
    public bool IsDBNull(int ordinal)
        => _stmt.GetColumnType(ordinal) == ColumnType.Null;

    /// <summary>
    /// Gets column type.
    /// </summary>
    public ColumnType GetColumnType(int ordinal) => _stmt.GetColumnType(ordinal);

    /// <summary>
    /// Gets value.
    /// </summary>
    public object? GetValue(int ordinal)
    {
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
    public long GetInt64(int ordinal) => _stmt.ColumnInt64(ordinal);
    /// <summary>
    /// Gets int32.
    /// </summary>
    public int GetInt32(int ordinal) => _stmt.ColumnInt(ordinal);
    /// <summary>
    /// Gets double.
    /// </summary>
    public double GetDouble(int ordinal) => _stmt.ColumnDouble(ordinal);
    /// <summary>
    /// Gets string.
    /// </summary>
    public string? GetString(int ordinal)
    {
        EnsureStringCache();
        if (_stringCacheVersions![ordinal] == _rowVersion)
            return _stringCache![ordinal];

        var result = _stmt.ColumnText(ordinal);
        _stringCache![ordinal] = result;
        _stringCacheVersions![ordinal] = _rowVersion;

        return result;
    }
    /// <summary>
    /// Gets blob.
    /// </summary>
    public byte[]? GetBlob(int ordinal) => _stmt.ColumnBlob(ordinal);
    /// <summary>
    /// Gets blob length.
    /// </summary>
    public int GetBlobLength(int ordinal) => _stmt.ColumnBytes(ordinal);
    /// <summary>
    /// Gets bytes.
    /// </summary>
    public int GetBytes(int ordinal, Span<byte> destination)
        => _stmt.CopyColumnBytes(ordinal, 0, destination);
    /// <summary>
    /// Gets bytes.
    /// </summary>
    public int GetBytes(int ordinal, int sourceOffset, Span<byte> destination)
        => _stmt.CopyColumnBytes(ordinal, sourceOffset, destination);
    /// <summary>
    /// Gets boolean.
    /// </summary>
    public bool GetBoolean(int ordinal) => _stmt.ColumnInt64(ordinal) != 0;
    /// <summary>
    /// Gets float.
    /// </summary>
    public float GetFloat(int ordinal) => (float)_stmt.ColumnDouble(ordinal);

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
    /// Performs the rows operation.
    /// </summary>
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
    /// Gets schema table.
    /// </summary>
    public DataTable GetSchemaTable()
    {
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
