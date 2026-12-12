using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static class AggregateFunctions
{
    internal static void RegisterAll()
    {
        A("count", -1, CountStep, CountFinal, CountInverse);
        A("__count_distinct", 1, CountDistinctStep, CountDistinctFinal);
        A("__sum_distinct", 1, SumDistinctStep, SumFinal);
        A("__total_distinct", 1, TotalDistinctStep, TotalFinal);
        A("__avg_distinct", 1, AvgDistinctStep, AvgFinal);
        A("sum", 1, SumStep, SumFinal, SumInverse);
        A("total", 1, TotalStep, TotalFinal, SumInverse);
        A("avg", 1, AvgStep, AvgFinal, AvgInverse);
        A("min", 1, MinStep, MinFinal);
        A("max", 1, MaxStep, MaxFinal);
        A("group_concat", -1, GroupConcatStep, GroupConcatFinal);
        A("string_agg", 2, GroupConcatStep, GroupConcatFinal);
        A("json_group_array", 1, JsonGroupArrayStep, JsonGroupArrayFinal);
        A("json_group_object", 2, JsonGroupObjectStep, JsonGroupObjectFinal);

        A("median", 1, MedianStep, MedianFinal);
        A("percentile", 2, PercentileStep, PercentileFinal);
        A("percentile_cont", 2, PercentileContStep, PercentileContFinal);
        A("percentile_disc", 2, PercentileDiscStep, PercentileDiscFinal);

        A("first", 1, FirstStep, FirstFinal);
        A("last", 1, LastStep, LastFinal);

        RegisterCollatedVariants("NOCASE", "__nocase");
        RegisterCollatedVariants("RTRIM", "__rtrim");
    }

    private static void RegisterCollatedVariants(string collation, string suffix)
    {
        A("min" + suffix, 1, (agg, args) => CollatedMinMaxStep(agg, args, collation, isMax: false), MinFinal);
        A("max" + suffix, 1, (agg, args) => CollatedMinMaxStep(agg, args, collation, isMax: true), MaxFinal);
        A("__count_distinct" + suffix, 1, (agg, args) =>
        {
            if (TryAddDistinctValue(agg, args, collation))
                agg.Long0++;
        }, CountDistinctFinal);
        A("__sum_distinct" + suffix, 1, (agg, args) =>
        {
            if (TryAddDistinctValue(agg, args, collation))
                SumStep(agg, args);
        }, SumFinal);
        A("__total_distinct" + suffix, 1, (agg, args) =>
        {
            if (TryAddDistinctValue(agg, args, collation))
                TotalStep(agg, args);
        }, TotalFinal);
        A("__avg_distinct" + suffix, 1, (agg, args) =>
        {
            if (TryAddDistinctValue(agg, args, collation))
                AvgStep(agg, args);
        }, AvgFinal);
    }

    private static void CollatedMinMaxStep(SatsaviAggContext agg, Mem[] args, string collation, bool isMax)
    {
        agg.UserData ??= new MinMaxState { IsMax = isMax };
        var st = (MinMaxState)agg.UserData;
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0)
            return;
        if (!st.HasBest)
        {
            st.HasBest = true;
            BuiltinFunctions.Copy(args[0], ref st.Best);
            return;
        }
        int cmp = VdbeMem.Compare(in args[0], in st.Best, collation);
        if ((isMax && cmp > 0) || (!isMax && cmp < 0))
            BuiltinFunctions.Copy(args[0], ref st.Best);
    }

    private static void A(string name, int nArg, SatsaviAggStepFunc step, SatsaviAggFinalFunc final, SatsaviAggInverseFunc? inverse = null)
        => FunctionRegistry.Register(new FuncDef(name, nArg, step, final, inverse));

    private static void CountStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) == 0)
            agg.Long0++;
    }

    private static void CountFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        ctx.SetInt64(agg.Long0);
    }

    private static void CountInverse(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) == 0)
            if (agg.Long0 > 0) agg.Long0--;
    }

    private static void CountDistinctStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0)
            return;

        var state = agg.UserData as DistinctValueSet;
        if (state == null)
        {
            state = new DistinctValueSet();
            agg.UserData = state;
        }

        if (state.TryAdd(in args[0]))
            agg.Long0++;
    }

    private static void CountDistinctFinal(SatsaviAggContext agg, SatsaviContext ctx)
        => ctx.SetInt64(agg.Long0);

    private static void SumDistinctStep(SatsaviAggContext agg, Mem[] args)
    {
        if (TryAddDistinctValue(agg, args))
            SumStep(agg, args);
    }

    private static void TotalDistinctStep(SatsaviAggContext agg, Mem[] args)
    {
        if (TryAddDistinctValue(agg, args))
            TotalStep(agg, args);
    }

    private static void AvgDistinctStep(SatsaviAggContext agg, Mem[] args)
    {
        if (TryAddDistinctValue(agg, args))
            AvgStep(agg, args);
    }

    private static bool TryAddDistinctValue(SatsaviAggContext aggregate, Mem[] args, string? collation = null)
    {
        if (aggregate.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0)
            return false;

        var state = aggregate.UserData as DistinctValueSet;
        if (state == null)
        {
            state = new DistinctValueSet(collation);
            aggregate.UserData = state;
        }

        return state.TryAdd(in args[0]);
    }

    private sealed class DistinctValueSet : IDisposable
    {
        private readonly Dictionary<int, List<Mem>> _buckets = new();
        private readonly string? _collation;

        public DistinctValueSet(string? collation = null) => _collation = collation;

        public bool TryAdd(in Mem value)
        {
            int hash = Hash(in value, _collation);
            if (!_buckets.TryGetValue(hash, out var bucket))
            {
                bucket = new List<Mem>(1);
                _buckets.Add(hash, bucket);
            }
            else
            {
                foreach (var existing in bucket)
                {
                    int cmp = _collation == null
                        ? BuiltinFunctions.MemCompare(in existing, in value)
                        : VdbeMem.Compare(in existing, in value, _collation);
                    if (cmp == 0)
                        return false;
                }
            }

            bucket.Add(Mem.CloneMem(value));
            return true;
        }

        public void Dispose()
        {
            foreach (var bucket in _buckets.Values)
            {
                for (int i = 0; i < bucket.Count; i++)
                {
                    var value = bucket[i];
                    value.Release();
                }
            }
            _buckets.Clear();
        }

        private static int Hash(in Mem value, string? collation)
        {
            unchecked
            {
                if ((value.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real)) != 0)
                {
                    double numeric = (value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
                        ? value.I
                        : value.R;
                    long bits = numeric == 0.0
                        ? 0
                        : double.IsNaN(numeric)
                            ? BitConverter.DoubleToInt64Bits(double.NaN)
                            : BitConverter.DoubleToInt64Bits(numeric);
                    return HashCode.Combine(1, bits);
                }

                bool text = (value.Flags & MemFlags.Str) != 0;
                int hash = text ? 17 : 31;
                if (value.Z != null)
                {
                    ReadOnlySpan<byte> bytes = value.Z.AsSpan(0, value.N);
                    bool noCase = text && string.Equals(collation, "NOCASE", StringComparison.OrdinalIgnoreCase);
                    if (text && string.Equals(collation, "RTRIM", StringComparison.OrdinalIgnoreCase))
                        bytes = bytes.TrimEnd((byte)' ');
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        byte b = bytes[i];
                        if (noCase && b >= (byte)'A' && b <= (byte)'Z')
                            b = (byte)(b + 32);
                        hash = (hash * 16777619) ^ b;
                    }
                }
                return hash;
            }
        }
    }

    private static void SumStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0) return;
        StepSum(agg, in args[0]);
    }

    internal static void StepSum(SatsaviAggContext agg, in Mem arg)
    {
        if ((arg.Flags & MemFlags.Null) != 0) return;
        agg.Bool1 = true;
        long integer = arg.I;
        bool isInteger = (arg.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (!isInteger && (arg.Flags & MemFlags.Real) == 0)
            isInteger = SqlNumericText.NumericType(in arg, out integer, out _) == SqlNumericKind.Integer;
        if (!isInteger)
        {
            agg.Bool0 = true;
            agg.Bool2 = false;
            agg.Double0 += SqlNumericText.ValueDouble(in arg);
            return;
        }

        if (!agg.Bool0 && !agg.Bool2)
        {
            try { agg.Long0 = checked(agg.Long0 + integer); }
            catch (OverflowException) { agg.Bool2 = true; }
        }
        agg.Double0 += integer;
    }

    private static void SumFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        if (!agg.Bool1) { ctx.SetNull(); return; }
        if (agg.Bool2) { ctx.SetError("integer overflow"); return; }
        if (!agg.Bool0) ctx.SetInt64(agg.Long0);
        else ctx.SetDouble(agg.Double0);
    }

    private static void SumInverse(SatsaviAggContext agg, Mem[] args)
    {
        if (!agg.Bool1 || agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        if ((args[0].Flags & MemFlags.Real) != 0)
            agg.Double0 -= args[0].R;
        else if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (!agg.Bool2)
            {
                try { agg.Long0 = checked(agg.Long0 - args[0].I); }
                catch (OverflowException) { agg.Bool2 = true; }
            }
            agg.Double0 -= (double)args[0].I;
        }
        else
            agg.Double0 -= BuiltinFunctions.ParseDouble(args[0]);
    }

    private static void TotalStep(SatsaviAggContext agg, Mem[] args)
        => SumStep(agg, args);

    private static void TotalFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        double total = 0.0;
        if (agg.Bool1)
            total = (!agg.Bool0 && !agg.Bool2) ? (double)agg.Long0 : agg.Double0;
        ctx.SetDouble(total);
    }

    private static void AvgStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        agg.Double0 += (args[0].Flags & MemFlags.Real) != 0 ? args[0].R :
                       (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? (double)args[0].I :
                       BuiltinFunctions.ParseDouble(args[0]);
        agg.Long0++;
    }

    private static void AvgFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        if (agg.Long0 == 0) { ctx.SetNull(); return; }
        ctx.SetDouble(agg.Double0 / agg.Long0);
    }

    private static void AvgInverse(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.Long0 == 0 || agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        var v = (args[0].Flags & MemFlags.Real) != 0 ? args[0].R :
                (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? (double)args[0].I :
                BuiltinFunctions.ParseDouble(args[0]);
        agg.Double0 -= v;
        agg.Long0--;
    }

    private sealed class MinMaxState { public Mem Best = new() { Flags = MemFlags.Null }; public bool HasBest; public bool IsMax; }

    private static void MinStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new MinMaxState { IsMax = false };
        AggMinMaxStep((MinMaxState)agg.UserData, args, agg.ArgCount, false);
    }

    private static void MaxStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new MinMaxState { IsMax = true };
        AggMinMaxStep((MinMaxState)agg.UserData, args, agg.ArgCount, true);
    }

    private static void AggMinMaxStep(MinMaxState st, Mem[] args, int argCount, bool isMax)
    {
        if (argCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        if (!st.HasBest)
        {
            st.HasBest = true;
            BuiltinFunctions.Copy(args[0], ref st.Best);
        }
        else
        {
            int cmp = BuiltinFunctions.MemCompare(args[0], st.Best);
            if ((isMax && cmp > 0) || (!isMax && cmp < 0))
                BuiltinFunctions.Copy(args[0], ref st.Best);
        }
    }

    private static void MinFinal(SatsaviAggContext agg, SatsaviContext ctx)
        => AggMinMaxFinal(agg, ctx);
    private static void MaxFinal(SatsaviAggContext agg, SatsaviContext ctx)
        => AggMinMaxFinal(agg, ctx);

    private static void AggMinMaxFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as MinMaxState;
        if (st == null || !st.HasBest) { ctx.SetNull(); return; }
        BuiltinFunctions.Copy(st.Best, ref ctx.Result);
    }

    private sealed class GroupConcatState
    {
        public readonly StringBuilder Sb = new();
        public string Sep = ",";
        public bool First = true;
    }

    private static void GroupConcatStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new GroupConcatState();
        var st = (GroupConcatState)agg.UserData;

        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;

        if (agg.ArgCount >= 2 && (args[1].Flags & MemFlags.Null) == 0)
            st.Sep = BuiltinFunctions.StrVal(args[1]) ?? ",";

        if (!st.First) st.Sb.Append(st.Sep);
        st.First = false;
        st.Sb.Append(BuiltinFunctions.StrVal(args[0]) ?? "");
    }

    private static void GroupConcatFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as GroupConcatState;
        if (st == null || st.First) { ctx.SetNull(); return; }
        ctx.SetText(st.Sb.ToString());
    }

    private sealed class JsonGroupArrayState { public readonly List<object?> Items = new(); }

    private static void JsonGroupArrayStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new JsonGroupArrayState();
        var st = (JsonGroupArrayState)agg.UserData;
        if (agg.ArgCount == 0) return;
        st.Items.Add(MemToJsonValue(args[0]));
    }

    private static void JsonGroupArrayFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as JsonGroupArrayState;
        if (st == null) { ctx.SetText("[]"); return; }
        ctx.SetText(JsonValueWriter.Serialize(st.Items));
    }

    [ThreadStatic] private static StringBuilder? _jsonObjSb;

    private sealed class JsonGroupObjectState { public readonly List<(string Key, object? Val)> Pairs = new(); }

    private static void JsonGroupObjectStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new JsonGroupObjectState();
        var st = (JsonGroupObjectState)agg.UserData;
        if (agg.ArgCount < 2 || (args[0].Flags & MemFlags.Null) != 0) return;
        string key = BuiltinFunctions.StrVal(args[0]) ?? "null";
        st.Pairs.Add((key, MemToJsonValue(args[1])));
    }

    private static void JsonGroupObjectFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as JsonGroupObjectState;
        if (st == null) { ctx.SetText("{}"); return; }
        var sb = _jsonObjSb ??= new StringBuilder(256);
        sb.Clear();
        sb.Append('{');
        bool first = true;
        foreach (var (k, v) in st.Pairs)
        {
            if (!first) sb.Append(',');
            JsonValueWriter.AppendQuoted(sb, k);
            sb.Append(':');
            sb.Append(JsonValueWriter.Serialize(v));
            first = false;
        }
        sb.Append('}');
        ctx.SetText(sb.ToString());
    }
    private sealed class SortedValuesState { public readonly List<double> Values = new(); }

    private static void MedianStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new SortedValuesState();
        var st = (SortedValuesState)agg.UserData;
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        st.Values.Add(MemToDouble(args[0]));
    }

    private static void MedianFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as SortedValuesState;
        if (st == null || st.Values.Count == 0) { ctx.SetNull(); return; }
        st.Values.Sort();
        int n = st.Values.Count;
        double result = (n % 2 == 1)
            ? st.Values[n / 2]
            : (st.Values[n / 2 - 1] + st.Values[n / 2]) / 2.0;
        ctx.SetDouble(result);
    }

    private sealed class PercentileState
    {
        public readonly List<double> Values = new();
        public double P = 50.0;
    }

    private static void PercentileStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new PercentileState();
        var st = (PercentileState)agg.UserData;
        if (agg.ArgCount < 2) return;
        if ((args[0].Flags & MemFlags.Null) == 0) st.Values.Add(MemToDouble(args[0]));
        if ((args[1].Flags & MemFlags.Null) == 0) st.P = MemToDouble(args[1]);
    }

    private static void PercentileFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as PercentileState;
        if (st == null || st.Values.Count == 0) { ctx.SetNull(); return; }
        st.Values.Sort();
        double p = Math.Clamp(st.P / 100.0, 0.0, 1.0);
        ctx.SetDouble(PercentileContCalc(st.Values, p));
    }

    private sealed class PercentileContState
    {
        public readonly List<double> Values = new();
        public double P = 0.5;
    }

    private static void PercentileContStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new PercentileContState();
        var st = (PercentileContState)agg.UserData;
        if (agg.ArgCount < 2) return;
        if ((args[0].Flags & MemFlags.Null) == 0) st.Values.Add(MemToDouble(args[0]));
        if ((args[1].Flags & MemFlags.Null) == 0) st.P = MemToDouble(args[1]);
    }

    private static void PercentileContFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as PercentileContState;
        if (st == null || st.Values.Count == 0) { ctx.SetNull(); return; }
        st.Values.Sort();
        ctx.SetDouble(PercentileContCalc(st.Values, Math.Clamp(st.P, 0.0, 1.0)));
    }

    private sealed class PercentileDiscState
    {
        public readonly List<double> Values = new();
        public double P = 0.5;
    }

    private static void PercentileDiscStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new PercentileDiscState();
        var st = (PercentileDiscState)agg.UserData;
        if (agg.ArgCount < 2) return;
        if ((args[0].Flags & MemFlags.Null) == 0) st.Values.Add(MemToDouble(args[0]));
        if ((args[1].Flags & MemFlags.Null) == 0) st.P = MemToDouble(args[1]);
    }

    private static void PercentileDiscFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as PercentileDiscState;
        if (st == null || st.Values.Count == 0) { ctx.SetNull(); return; }
        st.Values.Sort();
        double p = Math.Clamp(st.P, 0.0, 1.0);
        int idx = (int)Math.Ceiling(p * st.Values.Count) - 1;
        idx = Math.Clamp(idx, 0, st.Values.Count - 1);
        ctx.SetDouble(st.Values[idx]);
    }

    private static double PercentileContCalc(List<double> sorted, double p)
    {
        if (sorted.Count == 1) return sorted[0];
        double h = p * (sorted.Count - 1);
        int lo = (int)Math.Floor(h);
        int hi = Math.Min(lo + 1, sorted.Count - 1);
        return sorted[lo] + (h - lo) * (sorted[hi] - sorted[lo]);
    }

    private static double MemToDouble(Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        return BuiltinFunctions.ParseDouble(m);
    }

    private static object? MemToJsonValue(Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return null;
        if ((m.Flags & MemFlags.Int) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & MemFlags.IntReal) != 0) return (double)m.I;

        return BuiltinFunctions.StrVal(m) ?? "";
    }

    private sealed class FirstState { public Mem Value = new() { Flags = MemFlags.Null }; public bool HasValue; }

    private static void FirstStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        agg.UserData ??= new FirstState();
        var st = (FirstState)agg.UserData;
        if (!st.HasValue) { st.Value = args[0].Clone(); st.HasValue = true; }
    }

    private static void FirstFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as FirstState;
        if (st == null || !st.HasValue) { ctx.SetNull(); return; }
        BuiltinFunctions.CopyMemToCtx(st.Value, ctx);
    }

    private sealed class LastState { public Mem Value = new() { Flags = MemFlags.Null }; public bool HasValue; }

    private static void LastStep(SatsaviAggContext agg, Mem[] args)
    {
        if (agg.ArgCount == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        agg.UserData ??= new LastState();
        var st = (LastState)agg.UserData;
        st.Value = args[0].Clone();
        st.HasValue = true;
    }

    private static void LastFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as LastState;
        if (st == null || !st.HasValue) { ctx.SetNull(); return; }
        BuiltinFunctions.CopyMemToCtx(st.Value, ctx);
    }
}
