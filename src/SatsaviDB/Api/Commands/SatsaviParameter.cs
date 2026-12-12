namespace SatsaviDB;

public sealed class SatsaviParameter
{
    private string _parameterName = string.Empty;

    public string ParameterName
    {
        get => _parameterName;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _parameterName = value;
        }
    }

    private object? _value;
    public object? Value
    {
        get
        {
            if (!HasTypedValue)
                return _value;

            return TypedKind switch
            {
                TypeKind.Null => null,
                TypeKind.Int64 => TypedI64,
                TypeKind.Double => TypedR8,
                TypeKind.Text => TypedStr,
                TypeKind.Blob => TypedBlob,
                _ => _value,
            };
        }
        set
        {
            TypedStr = null;
            TypedBlob = null;
            switch (value)
            {
                case null:
                case DBNull:
                    SetNull();
                    break;
                case bool v:
                    SetInt64(v ? 1 : 0);
                    break;
                case byte v:
                    SetInt64(v);
                    break;
                case short v:
                    SetInt64(v);
                    break;
                case int v:
                    SetInt64(v);
                    break;
                case long v:
                    SetInt64(v);
                    break;
                case float v:
                    SetDouble(v);
                    break;
                case double v:
                    SetDouble(v);
                    break;
                case decimal v:
                    SetDouble((double)v);
                    break;
                case string v:
                    SetText(v);
                    break;
                case byte[] v:
                    SetBlob(v);
                    break;
                default:
                    _value = value;
                    HasTypedValue = false;
                    break;
            }
        }
    }

    internal int ParameterIndex { get; set; }

    internal enum TypeKind : byte { None, Null, Int64, Double, Text, Blob }
    internal TypeKind TypedKind;
    internal long TypedI64;
    internal double TypedR8;
    internal string? TypedStr;
    internal byte[]? TypedBlob;
    internal bool HasTypedValue;

    public void SetInt64(long v) { _value = null; TypedKind = TypeKind.Int64; TypedI64 = v; HasTypedValue = true; }
    public void SetInt32(int v) => SetInt64(v);
    public void SetDouble(double v) { _value = null; TypedKind = TypeKind.Double; TypedR8 = v; HasTypedValue = true; }
    public void SetText(string? v) { _value = null; TypedKind = v == null ? TypeKind.Null : TypeKind.Text; TypedStr = v; HasTypedValue = true; }
    public void SetBlob(byte[]? v) { _value = null; TypedKind = v == null ? TypeKind.Null : TypeKind.Blob; TypedBlob = v; HasTypedValue = true; }
    public void SetNull() { _value = null; TypedKind = TypeKind.Null; HasTypedValue = true; }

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
    {
        get
        {
            ArgumentNullException.ThrowIfNull(name);
            return _list.Find(p => string.Equals(p.ParameterName, name,
                       StringComparison.OrdinalIgnoreCase))
                   ?? throw new KeyNotFoundException(name);
        }
    }

    public SatsaviParameter Add(SatsaviParameter p)
    {
        ArgumentNullException.ThrowIfNull(p);
        _list.Add(p);
        return p;
    }

    public SatsaviParameter AddWithValue(string name, object? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        var p = new SatsaviParameter();
        p.ParameterName = name;
        switch (value)
        {
            case null:
            case DBNull:
                p.SetNull();
                break;
            case bool v:
                p.SetInt64(v ? 1 : 0);
                break;
            case byte v:
                p.SetInt64(v);
                break;
            case short v:
                p.SetInt64(v);
                break;
            case int v:
                p.SetInt64(v);
                break;
            case long v:
                p.SetInt64(v);
                break;
            case float v:
                p.SetDouble(v);
                break;
            case double v:
                p.SetDouble(v);
                break;
            case decimal v:
                p.SetDouble((double)v);
                break;
            case string v:
                p.SetText(v);
                break;
            case byte[] v:
                p.SetBlob(v);
                break;
            default:
                p.Value = value;
                break;
        }
        _list.Add(p);
        return p;
    }

    public void Clear()
    {
        _list.Clear();
    }

    public bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _list.Exists(p => string.Equals(p.ParameterName, name,
            StringComparison.OrdinalIgnoreCase));
    }

    public System.Collections.Generic.IEnumerable<SatsaviParameter> All => _list;

    internal System.Collections.Generic.List<SatsaviParameter> InternalList => _list;
}
