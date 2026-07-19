using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal sealed class SatsaviContext
{
    private Mem[]? _arr;
    private int _idx;
    public int ArgCount { get; set; }

    public ref Mem Result
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _arr![_idx];
    }

    public object? Db;
    public SatsaviContext() { }

    public void Reset(Mem[] arr, int idx, int argCount, object? db = null)
    {
        _arr = arr;
        _idx = idx;
        ArgCount = argCount;
        Db = db;
    }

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
    public void SetTextSpan(ReadOnlySpan<byte> s) => Result.SetStringSpan(s);
    public void SetBlob(byte[] b) => Result.SetBlob(b, b.Length);
    public void SetBlobSpan(ReadOnlySpan<byte> b) => Result.SetBlobSpan(b);
    public void SetError(string msg) => throw new SatsaviDB.SatsaviException(msg);
}

internal sealed class SatsaviAggContext
{
    public object? UserData;
    public int ArgCount { get; set; }
    public long Long0;
    public long Long1;
    public double Double0;
    public bool Bool0;
    public bool Bool1;
    public bool Bool2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reset()
    {
        if (UserData is IDisposable disposable)
            disposable.Dispose();
        UserData = null;
        ArgCount = 0;
        Long0 = 0;
        Long1 = 0;
        Double0 = 0;
        Bool0 = false;
        Bool1 = false;
        Bool2 = false;
    }
}

internal enum SatsaviAggFastKind : byte
{
    None = 0,
    Count,
    Sum,
    Total,
    Avg,
    Min,
    Max
}

internal delegate void SatsaviScalarFunc(SatsaviContext ctx, Mem[] args);

internal delegate void SatsaviAggStepFunc(SatsaviAggContext agg, Mem[] args);

internal delegate void SatsaviAggFinalFunc(SatsaviAggContext agg, SatsaviContext result);

internal delegate void SatsaviAggInverseFunc(SatsaviAggContext agg, Mem[] args);

internal sealed class FuncDef
{
    public string Name;

    public int NArg;
    public SatsaviScalarFunc? Scalar;
    public SatsaviAggStepFunc? Step;
    public SatsaviAggFinalFunc? Final;
    public SatsaviAggInverseFunc? Inverse;
    public SatsaviAggFastKind AggFastKind;

    public FuncDef(string name, int nArg, SatsaviScalarFunc scalar)
    {
        Name = name; NArg = nArg; Scalar = scalar;
    }
    public FuncDef(string name, int nArg, SatsaviAggStepFunc step, SatsaviAggFinalFunc final, SatsaviAggInverseFunc? inverse = null)
    {
        Name = name; NArg = nArg; Step = step; Final = final; Inverse = inverse;
        AggFastKind = name.ToLowerInvariant() switch
        {
            "count" => SatsaviAggFastKind.Count,
            "sum" => SatsaviAggFastKind.Sum,
            "total" => SatsaviAggFastKind.Total,
            "avg" => SatsaviAggFastKind.Avg,
            "min" => SatsaviAggFastKind.Min,
            "max" => SatsaviAggFastKind.Max,
            _ => SatsaviAggFastKind.None,
        };
    }
}

internal static class FunctionRegistry
{
    private static readonly ConcurrentDictionary<string, FuncDef> _funcs =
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
        _funcs[func.Name] = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FuncDef? Lookup(string? name)
    {
        if (name == null) return null;
        return _funcs.TryGetValue(name, out var f) ? f : null;
    }

    public static IReadOnlyList<string> GetAllNames()
    {
        return _funcs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
