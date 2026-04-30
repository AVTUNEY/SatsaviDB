namespace SatsaviDB;

public sealed class SatsaviParameter
{
    public string ParameterName { get; set; } = string.Empty;

    private object? _value;
    public object? Value
    {
        get => _value;
        set { _value = value; HasTypedValue = false; }
    }

    public int ParameterIndex { get; set; }

    internal enum TypeKind : byte { None, Null, Int64, Double, Text, Blob }
    internal TypeKind TypedKind;
    internal long TypedI64;
    internal double TypedR8;
    internal string? TypedStr;
    internal byte[]? TypedBlob;
    internal bool HasTypedValue;

    public void SetInt64(long v) { TypedKind = TypeKind.Int64; TypedI64 = v; HasTypedValue = true; }
    public void SetInt32(int v) => SetInt64(v);
    public void SetDouble(double v) { TypedKind = TypeKind.Double; TypedR8 = v; HasTypedValue = true; }
    public void SetText(string? v) { TypedKind = v == null ? TypeKind.Null : TypeKind.Text; TypedStr = v; HasTypedValue = true; }
    public void SetBlob(byte[]? v) { TypedKind = v == null ? TypeKind.Null : TypeKind.Blob; TypedBlob = v; HasTypedValue = true; }
    public void SetNull() { TypedKind = TypeKind.Null; HasTypedValue = true; }

    public SatsaviParameter() { }

    public SatsaviParameter(string name, object? value)
    {
        ParameterName = name;
        Value = value;
    }

    public SatsaviParameter(int index, object? value)
    {
        ParameterIndex = index;
        Value = value;
    }
}

public sealed class SatsaviParameterCollection
{
    private readonly System.Collections.Generic.List<SatsaviParameter> _list = new();

    public int Count => _list.Count;

    public SatsaviParameter this[int i] => _list[i];
    public SatsaviParameter this[string name]
        => _list.Find(p => string.Equals(p.ParameterName, name,
               StringComparison.OrdinalIgnoreCase))
           ?? throw new KeyNotFoundException(name);

    public SatsaviParameter Add(SatsaviParameter p) { _list.Add(p); return p; }

    public SatsaviParameter AddWithValue(string name, object? value)
    {
        var p = new SatsaviParameter(name, value);
        _list.Add(p);
        return p;
    }

    public void Clear() => _list.Clear();

    public bool Contains(string name)
        => _list.Exists(p => string.Equals(p.ParameterName, name,
               StringComparison.OrdinalIgnoreCase));

    public System.Collections.Generic.IEnumerable<SatsaviParameter> All => _list;

    internal System.Collections.Generic.List<SatsaviParameter> InternalList => _list;
}
