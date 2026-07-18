namespace SatsaviDB;

/// <summary>
/// Represents a named or positional value bound to a command.
/// </summary>
/// <remarks>
/// Typed setters avoid boxing primitive values on repeated bindings. Text and
/// blob values remain owned by the caller and must not be mutated while their
/// command is executing. A parameter remains a valid caller-owned object after
/// removal from or clearing of a parameter collection.
/// </remarks>
public sealed class SatsaviParameter
{
    private string _parameterName = string.Empty;

    /// <summary>
    /// Gets or sets parameter name.
    /// </summary>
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
    /// <summary>
    /// Gets or sets the boxed parameter value. Prefer typed setters in repeated
    /// performance-sensitive bindings.
    /// </summary>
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

    /// <summary>
    /// Binds a 64-bit signed integer without boxing.
    /// </summary>
    public void SetInt64(long v) { _value = null; TypedKind = TypeKind.Int64; TypedI64 = v; HasTypedValue = true; }
    /// <summary>
    /// Binds a 32-bit signed integer without boxing.
    /// </summary>
    public void SetInt32(int v) => SetInt64(v);
    /// <summary>
    /// Binds a double-precision floating-point value without boxing.
    /// </summary>
    public void SetDouble(double v) { _value = null; TypedKind = TypeKind.Double; TypedR8 = v; HasTypedValue = true; }
    /// <summary>
    /// Binds text, or SQL null when the value is <see langword="null"/>.
    /// </summary>
    public void SetText(string? v) { _value = null; TypedKind = v == null ? TypeKind.Null : TypeKind.Text; TypedStr = v; HasTypedValue = true; }
    /// <summary>
    /// Binds a blob, or SQL null when the value is <see langword="null"/>.
    /// </summary>
    public void SetBlob(byte[]? v) { _value = null; TypedKind = v == null ? TypeKind.Null : TypeKind.Blob; TypedBlob = v; HasTypedValue = true; }
    /// <summary>
    /// Binds SQL null without allocating a value object.
    /// </summary>
    public void SetNull() { _value = null; TypedKind = TypeKind.Null; HasTypedValue = true; }

    /// <summary>
    /// Initializes a new instance of the satsavi parameter type.
    /// </summary>
    public SatsaviParameter() { }

    /// <summary>
    /// Initializes a new instance of the satsavi parameter type.
    /// </summary>
    public SatsaviParameter(string name, object? value)
    {
        ParameterName = name;
        Value = value;
    }

    /// <summary>
    /// Initializes a new instance of the satsavi parameter type.
    /// </summary>
    public SatsaviParameter(int index, object? value)
    {
        ParameterIndex = index;
        Value = value;
    }
}

/// <summary>
/// Represents the mutable parameter bindings owned by a command.
/// </summary>
/// <remarks>
/// The collection is not thread-safe and must not be modified during execution.
/// Removing or clearing entries does not mutate the parameter objects previously
/// returned to the caller.
/// </remarks>
public sealed class SatsaviParameterCollection
{
    private readonly System.Collections.Generic.List<SatsaviParameter> _list = new();

    /// <summary>
    /// Gets count.
    /// </summary>
    public int Count => _list.Count;

    /// <summary>
    /// Gets indexed value.
    /// </summary>
    public SatsaviParameter this[int i] => _list[i];
    /// <summary>
    /// Gets indexed value.
    /// </summary>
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

    /// <summary>
    /// Performs the add operation.
    /// </summary>
    public SatsaviParameter Add(SatsaviParameter p)
    {
        ArgumentNullException.ThrowIfNull(p);
        _list.Add(p);
        return p;
    }

    /// <summary>
    /// Creates, adds, and returns a new caller-owned parameter.
    /// </summary>
    /// <remarks>
    /// This convenience method allocates the returned parameter. For repeated
    /// execution, retain that parameter and update it through a typed setter.
    /// </remarks>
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

    /// <summary>
    /// Removes all entries without mutating the removed parameter objects.
    /// </summary>
    public void Clear()
    {
        _list.Clear();
    }

    /// <summary>
    /// Performs the contains operation.
    /// </summary>
    public bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _list.Exists(p => string.Equals(p.ParameterName, name,
            StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gets all.
    /// </summary>
    public System.Collections.Generic.IEnumerable<SatsaviParameter> All => _list;

    internal System.Collections.Generic.List<SatsaviParameter> InternalList => _list;
}
