using SatsaviDB.Vdbe;
using System.Data;

namespace SatsaviDB;

public sealed class SatsaviDataReader : IDisposable
{
    private SatsaviStatement _stmt;
    private bool _open;
    private bool _hasRow;
    private bool _done;
    private string?[]? _stringCache;
    private int _cachedRowId = -1;

    internal SatsaviDataReader(SatsaviStatement stmt)
    {
        _stmt = stmt;
        _open = true;
        Advance();
    }

    internal void Rebind(SatsaviStatement stmt)
    {
        _stmt = stmt;
        _open = true;
        _hasRow = false;
        _done = false;
        _cachedRowId = -1;
        _stringCache = null;
        Advance();
    }

    public bool Read()
    {
        if (_done) return false;

        if (_hasRow)
        {
            _hasRow = false;
            _cachedRowId = -1;  // Invalidate cache on row change
            return true;
        }

        var result = _stmt.Step();
        if (result == StepResult.Row)
        {
            _cachedRowId = -1;  // Invalidate cache on new row
            return true;
        }
        _done = true;
        return false;
    }

    private void Advance()
    {
        var result = _stmt.Step();
        if (result == StepResult.Error)
        {
            _done = true;
            throw new SatsaviException(_stmt.ErrMsg ?? "Error executing statement.");
        }
        _hasRow = result == StepResult.Row;
        if (!_hasRow) _done = true;
        else _cachedRowId = 0;  // Mark as new row
    }

    public int FieldCount => _stmt.ColumnCount;

    public string GetName(int ordinal) => _stmt.ColumnName(ordinal) ?? $"col{ordinal}";

    public int GetOrdinal(string name)
    {
        for (int i = 0; i < _stmt.ColumnCount; i++)
            if (string.Equals(_stmt.ColumnName(i), name, StringComparison.OrdinalIgnoreCase))
                return i;
        throw new IndexOutOfRangeException($"Column '{name}' not found.");
    }

    public string GetDataTypeName(int ordinal)
        => _stmt.GetColumnType(ordinal) switch
        {
            ColumnType.Integer => "INTEGER",
            ColumnType.Float => "REAL",
            ColumnType.Text => "TEXT",
            ColumnType.Blob => "BLOB",
            _ => "NULL",
        };

    public bool IsDBNull(int ordinal)
        => _stmt.GetColumnType(ordinal) == ColumnType.Null;

    public object? GetValue(int ordinal) => _stmt.ColumnValue(ordinal);

    public long GetInt64(int ordinal) => _stmt.ColumnInt64(ordinal);
    public int GetInt32(int ordinal) => _stmt.ColumnInt(ordinal);
    public double GetDouble(int ordinal) => _stmt.ColumnDouble(ordinal);
    public string? GetString(int ordinal)
    {
        if (_stringCache == null)
            _stringCache = new string?[_stmt.ColumnCount];
        
        if (_cachedRowId == 0 && ordinal < _stringCache.Length)
            return _stringCache[ordinal];
        
        var result = _stmt.ColumnText(ordinal);
        if (_cachedRowId == 0 && ordinal < _stringCache.Length)
            _stringCache[ordinal] = result;
        
        return result;
    }
    public byte[]? GetBlob(int ordinal) => _stmt.ColumnBlob(ordinal);
    public bool GetBoolean(int ordinal) => _stmt.ColumnInt64(ordinal) != 0;
    public float GetFloat(int ordinal) => (float)_stmt.ColumnDouble(ordinal);

    public object? this[int ordinal] => GetValue(ordinal);
    public object? this[string name] => GetValue(GetOrdinal(name));

    public int GetValues(object?[] values)
    {
        int n = Math.Min(values.Length, _stmt.ColumnCount);
        for (int i = 0; i < n; i++) values[i] = GetValue(i);
        return n;
    }

    public bool HasRows => !_done || _hasRow;
    public bool IsClosed => !_open;

    public IEnumerable<Dictionary<string, object?>> Rows()
    {
        do
        {
            if (!_hasRow) yield break;
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _stmt.ColumnCount; i++)
                row[GetName(i)] = GetValue(i);
            yield return row;
        }
        while (Read());
    }

    public void Dispose()
    {
        if (!_open) return;
        _open = false;
        _stmt.Reset();
    }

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

        for (int i = 0; i < _stmt.ColumnCount; i++)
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
