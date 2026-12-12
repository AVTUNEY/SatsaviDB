using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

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
    public void SetJson(string json)
    {
        SetText(json);
        Result.MarkJson();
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
    public bool SkipBareColumnLoad;
    public SumAccumulator Sum;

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
        SkipBareColumnLoad = false;
        Sum = default;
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
    public int MinArgs;
    public int MaxArgs;
    public SatsaviScalarFunc? Scalar;
    public SatsaviAggStepFunc? Step;
    public SatsaviAggFinalFunc? Final;
    public SatsaviAggInverseFunc? Inverse;
    public SatsaviAggFastKind AggFastKind;

    public FuncDef(string name, int nArg, SatsaviScalarFunc scalar)
    {
        Name = name; NArg = nArg; Scalar = scalar;
        (MinArgs, MaxArgs) = DefaultArgRange(nArg);
    }
    public FuncDef(string name, int nArg, SatsaviAggStepFunc step, SatsaviAggFinalFunc final, SatsaviAggInverseFunc? inverse = null)
    {
        Name = name; NArg = nArg; Step = step; Final = final; Inverse = inverse;
        (MinArgs, MaxArgs) = DefaultArgRange(nArg);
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

    public bool IsAggregate => Step != null;

    public bool AcceptsArgCount(int argCount) => argCount >= MinArgs && argCount <= MaxArgs;

    private static (int Min, int Max) DefaultArgRange(int nArg)
        => nArg >= 0 ? (nArg, nArg) : (0, int.MaxValue);
}

internal enum FunctionCallCheck
{
    Ok,
    NoSuchFunction,
    WrongArgumentCount,
    WindowFunctionWithoutOver,
    NotAWindowFunction,
}

internal static class FunctionRegistry
{
    public const string ScalarMaxName = "__scalar_max";
    public const string ScalarMinName = "__scalar_min";

    private static readonly ConcurrentDictionary<string, FuncDef[]> _funcs =
        new(SqlIdentifier.Comparer);

    private static readonly Dictionary<string, (int Min, int Max)> s_windowFunctions =
        new(SqlIdentifier.Comparer)
        {
            ["row_number"] = (0, 0),
            ["rank"] = (0, 0),
            ["dense_rank"] = (0, 0),
            ["percent_rank"] = (0, 0),
            ["cume_dist"] = (0, 0),
            ["ntile"] = (1, 1),
            ["lag"] = (1, 3),
            ["lead"] = (1, 3),
            ["first_value"] = (1, 1),
            ["last_value"] = (1, 1),
            ["nth_value"] = (2, 2),
        };

    private static readonly (string Name, int Min, int Max)[] s_variadicArgRanges =
    {
        ("count", 0, 1),
        ("group_concat", 1, 2),
        ("trim", 1, 2),
        ("ltrim", 1, 2),
        ("rtrim", 1, 2),
        ("substr", 2, 3),
        ("substring", 2, 3),
        ("round", 1, 2),
        ("unhex", 1, 2),
        ("like", 2, 3),
        ("log", 1, 2),
        ("coalesce", 2, int.MaxValue),
        ("concat", 1, int.MaxValue),
        ("concat_ws", 2, int.MaxValue),
        ("max", 2, int.MaxValue),
        ("min", 2, int.MaxValue),
        (ScalarMaxName, 2, int.MaxValue),
        (ScalarMinName, 2, int.MaxValue),
        ("charindex", 2, 3),
        ("json_type", 1, 2),
        ("jsonb_type", 1, 2),
        ("json_extract", 1, int.MaxValue),
        ("jsonb_extract", 1, int.MaxValue),
        ("json_array_length", 1, 2),
        ("jsonb_array_length", 1, 2),
        ("json_set", 1, int.MaxValue),
        ("jsonb_set", 1, int.MaxValue),
        ("json_insert", 1, int.MaxValue),
        ("jsonb_insert", 1, int.MaxValue),
        ("json_replace", 1, int.MaxValue),
        ("jsonb_replace", 1, int.MaxValue),
        ("json_remove", 1, int.MaxValue),
        ("jsonb_remove", 1, int.MaxValue),
    };

    static FunctionRegistry()
    {
        BuiltinFunctions.RegisterAll();
        AggregateFunctions.RegisterAll();
        DateTimeFunctions.RegisterAll();
        JsonFunctions.RegisterAll();
        foreach ((string name, int min, int max) in s_variadicArgRanges)
        {
            foreach (FuncDef def in Overloads(name))
            {
                if (def.NArg < 0)
                    (def.MinArgs, def.MaxArgs) = (min, max);
            }
        }
    }

    public static void Register(FuncDef func)
    {
        _funcs.AddOrUpdate(
            func.Name,
            static (_, added) => new[] { added },
            static (_, existing, added) =>
            {
                for (int i = 0; i < existing.Length; i++)
                {
                    if (existing[i].NArg == added.NArg && existing[i].IsAggregate == added.IsAggregate)
                    {
                        var replaced = (FuncDef[])existing.Clone();
                        replaced[i] = added;
                        return replaced;
                    }
                }
                var grown = new FuncDef[existing.Length + 1];
                existing.CopyTo(grown, 0);
                grown[^1] = added;
                return grown;
            },
            func);
    }

    public static FuncDef? LookupScalar(string? name, int argCount)
    {
        FuncDef? variadic = null;
        foreach (FuncDef def in Overloads(name))
        {
            if (def.Scalar == null || !def.AcceptsArgCount(argCount))
                continue;
            if (def.NArg == argCount)
                return def;
            variadic ??= def;
        }
        return variadic;
    }

    public static FuncDef? LookupAggregate(string? name)
    {
        foreach (FuncDef def in Overloads(name))
        {
            if (def.IsAggregate)
                return def;
        }
        return null;
    }

    public static FunctionCallCheck CheckCall(string name, int argCount, bool isWindowCall)
    {
        bool known = false;
        bool isScalar = false;
        foreach (FuncDef def in Overloads(name))
        {
            known = true;
            if (!def.AcceptsArgCount(argCount) || (def.Scalar == null && !def.IsAggregate))
                continue;
            if (!isWindowCall || def.IsAggregate)
                return FunctionCallCheck.Ok;
            isScalar = true;
        }

        if (isScalar)
            return FunctionCallCheck.NotAWindowFunction;

        if (s_windowFunctions.TryGetValue(name, out var window))
        {
            if (!isWindowCall)
                return FunctionCallCheck.WindowFunctionWithoutOver;
            known = true;
            if (argCount >= window.Min && argCount <= window.Max)
                return FunctionCallCheck.Ok;
        }

        return known ? FunctionCallCheck.WrongArgumentCount : FunctionCallCheck.NoSuchFunction;
    }

    public static bool IsBuiltInWindowFunction(string name) => s_windowFunctions.ContainsKey(name);

    public static string? ScalarOverloadOfAggregate(string name, int argCount)
    {
        if (argCount < 2)
            return null;
        if (SqlIdentifier.Equals(name, "max"))
            return ScalarMaxName;
        if (SqlIdentifier.Equals(name, "min"))
            return ScalarMinName;
        return null;
    }

    public static string DisplayName(string name)
    {
        if (SqlIdentifier.Equals(name, ScalarMaxName))
            return "MAX";
        if (SqlIdentifier.Equals(name, ScalarMinName))
            return "MIN";
        return name;
    }

    public static IReadOnlyList<string> GetAllNames()
    {
        return _funcs.Keys
            .Where(k => k != ScalarMaxName && k != ScalarMinName)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static FuncDef[] Overloads(string? name)
    {
        if (name == null)
            return Array.Empty<FuncDef>();
        return _funcs.TryGetValue(name, out FuncDef[]? defs) ? defs : Array.Empty<FuncDef>();
    }
}
