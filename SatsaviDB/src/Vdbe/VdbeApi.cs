using System.Text;

namespace SatsaviDB.Vdbe;

public sealed class SatsaviStatement : IDisposable
{
    private readonly Vdbe _v;
    private readonly VdbeExecutor _exec;
    private bool _disposed;

    internal Vdbe InternalVdbe => _v;

    public SatsaviStatement(Vdbe v)
    {
        _v = v;
        _exec = new VdbeExecutor(v);
    }

    public StepResult Step()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _exec.Step();
    }
    
    public void Reset()
    {
        _v.Pc = 0;
        _v.Rc = 0;
        _v.NChange = 0;
        _v.EVdbeState = VdbeState.Init;
        _v.PResultRow = null;
        _v.ZErrMsg = null;

        if (_v.Db is SatsaviConnection conn) conn.Changes = 0;
    }
    
    public void FinalizeStatement() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var m in _v.AMem) m.Release();
        foreach (var m in _v.AVar) m.Release();
        _v.EVdbeState = VdbeState.Halt;
    }


    public void BindNull(int index)
    {
        var m = VarAt(index);
        m?.SetNull();
    }

    public void BindInt64(int index, long value)
    {
        var m = VarAt(index);
        m?.SetInt64(value);
    }

    public void BindInt(int index, int value) => BindInt64(index, value);

    public void BindDouble(int index, double value)
    {
        var m = VarAt(index);
        m?.SetDouble(value);
    }

    public void BindText(int index, string? value)
    {
        var m = VarAt(index);
        if (m == null) return;
        if (value == null) { m.SetNull(); return; }
        var b = Encoding.UTF8.GetBytes(value);
        m.SetString(b, b.Length);
    }

    public void BindBlob(int index, byte[]? value)
    {
        var m = VarAt(index);
        if (m == null) return;
        if (value == null) { m.SetNull(); return; }
        m.SetBlob(value, value.Length);
    }

    private Mem? VarAt(int index)
    {
        int i = index - 1;
        return (i >= 0 && i < _v.AVar.Length) ? _v.AVar[i] : null;
    }


    public int ColumnCount => _v.NResColumn;

    public string? ColumnName(int col)
    {
        if (_v.AColName == null || col < 0 || col >= _v.NResColumn) return null;
        var m = _v.AColName[col];
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return null;
    }


    private Mem? ColMem(int col)
    {
        var row = _v.PResultRow;
        return (row != null && col >= 0 && col < row.Length) ? row[col] : null;
    }

    public object? ColumnValue(int col) => ColMem(col)?.ToObject();

    public long ColumnInt64(int col)
    {
        var m = ColMem(col);
        if (m == null) return 0;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return (long)m.R;
        if (VdbeMem.ToInteger(m, out long v)) return v;
        return 0;
    }

    public int ColumnInt(int col) => (int)ColumnInt64(col);

    public double ColumnDouble(int col)
    {
        var m = ColMem(col);
        if (m == null) return 0.0;
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        if (VdbeMem.ToReal(m, out double v)) return v;
        return 0.0;
    }

    public string? ColumnText(int col)
    {
        var m = ColMem(col);
        if (m == null || (m.Flags & MemFlags.Null) != 0) return null;
        VdbeMem.Stringify(m);
        return m.Z != null ? Encoding.UTF8.GetString(m.Z, 0, m.N) : string.Empty;
    }

    public byte[]? ColumnBlob(int col)
    {
        var m = ColMem(col);
        if (m == null || (m.Flags & MemFlags.Null) != 0) return null;
        return m.Z?[..m.N];
    }

    public int ColumnBytes(int col)
    {
        var m = ColMem(col);
        return m?.N ?? 0;
    }

    public ColumnType GetColumnType(int col)
    {
        var m = ColMem(col);
        if (m == null) return ColumnType.Null;
        if ((m.Flags & MemFlags.Null) != 0) return ColumnType.Null;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return ColumnType.Integer;
        if ((m.Flags & MemFlags.Real) != 0) return ColumnType.Float;
        if ((m.Flags & MemFlags.Str) != 0) return ColumnType.Text;
        if ((m.Flags & MemFlags.Blob) != 0) return ColumnType.Blob;
        return ColumnType.Null;
    }

    public Vdbe Vdbe => _v;
    public string? Sql => _v.ZSql;
    public string? ErrMsg => _v.ZErrMsg;
    public int LastInsertRowid => (int)_v.NChange;
    public long Changes => _v.NChange;
    public bool ReadOnly => _v.ReadOnly;
}


public enum ColumnType : int
{
    Integer = 1,
    Float = 2,
    Text = 3,
    Blob = 4,
    Null = 5,
}
