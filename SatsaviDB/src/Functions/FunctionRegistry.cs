using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Functions;

public sealed class SatsaviContext
{
    public Mem Result = null!;

    public object? Db;
    public SatsaviContext() { }
    public SatsaviContext(Mem result, object? db = null) { Result = result; Db = db; }

    public void Reset(Mem result, object? db = null) { Result = result; Db = db; }

    public void SetNull() => Result.SetNull();
    public void SetInt64(long v) => Result.SetInt64(v);
    public void SetDouble(double v) => Result.SetDouble(v);
    public void SetText(string s)
    {
        int byteLen = System.Text.Encoding.UTF8.GetByteCount(s);
        var bytes = new byte[byteLen];
        System.Text.Encoding.UTF8.GetBytes(s, 0, s.Length, bytes, 0);
        Result.SetString(bytes, byteLen);
    }
    public void SetBlob(byte[] b) => Result.SetBlob(b, b.Length);
    public void SetError(string msg) => SetNull();
}

public sealed class SatsaviAggContext
{

    public object? UserData;
}

public delegate void SatsaviScalarFunc(SatsaviContext ctx, Mem[] args);

public delegate void SatsaviAggStepFunc(SatsaviAggContext agg, Mem[] args);

public delegate void SatsaviAggFinalFunc(SatsaviAggContext agg, SatsaviContext result);

public delegate void SatsaviAggInverseFunc(SatsaviAggContext agg, Mem[] args);

public sealed class FuncDef
{
    public string Name;

    public int NArg;
    public SatsaviScalarFunc? Scalar;
    public SatsaviAggStepFunc? Step;
    public SatsaviAggFinalFunc? Final;
    public SatsaviAggInverseFunc? Inverse;

    public FuncDef(string name, int nArg, SatsaviScalarFunc scalar)
    {
        Name = name; NArg = nArg; Scalar = scalar;
    }
    public FuncDef(string name, int nArg, SatsaviAggStepFunc step, SatsaviAggFinalFunc final, SatsaviAggInverseFunc? inverse = null)
    {
        Name = name; NArg = nArg; Step = step; Final = final; Inverse = inverse;
    }
}

public static class FunctionRegistry
{
    private static readonly Dictionary<string, FuncDef> _funcs =
        new(StringComparer.OrdinalIgnoreCase);

    static FunctionRegistry()
    {
        BuiltinFunctions.RegisterAll();
        AggregateFunctions.RegisterAll();
        DateTimeFunctions.RegisterAll();
        JsonFunctions.RegisterAll();
    }

    public static void Register(FuncDef func)
    {
        lock (_funcs) _funcs[func.Name] = func;
    }

    public static FuncDef? Lookup(string? name)
    {
        if (name == null) return null;
        lock (_funcs) return _funcs.GetValueOrDefault(name);
    }

    public static IReadOnlyList<string> GetAllNames()
    {
        lock (_funcs)
            return _funcs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
