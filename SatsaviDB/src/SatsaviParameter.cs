namespace SatsaviDB;

public sealed class SatsaviParameter
{
    public string ParameterName { get; set; } = string.Empty;
    public object? Value { get; set; }

    public int ParameterIndex { get; set; }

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
}
