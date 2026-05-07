using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Functions;

internal static class AggregateFunctions
{
    internal static void RegisterAll()
    {
        A("count", -1, CountStep, CountFinal, CountInverse);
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
    }

    private static void A(string name, int nArg, SatsaviAggStepFunc step, SatsaviAggFinalFunc final, SatsaviAggInverseFunc? inverse = null)
        => FunctionRegistry.Register(new FuncDef(name, nArg, step, final, inverse));

    private sealed class CountState { public long N; }

    private static void CountStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new CountState();
        var st = (CountState)agg.UserData;

        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) == 0)
            st.N++;
    }

    private static void CountFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as CountState;
        ctx.SetInt64(st?.N ?? 0);
    }

    private static void CountInverse(SatsaviAggContext agg, Mem[] args)
    {
        var st = agg.UserData as CountState;
        if (st == null) return;
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) == 0)
            if (st.N > 0) st.N--;
    }

    private sealed class SumState
    {
        public double Sum;
        public bool HasReal;
        public bool HasValue;
        public long ISum;
        public bool Overflow;
    }

    private static void SumStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new SumState();
        var st = (SumState)agg.UserData;
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        st.HasValue = true;
        if ((args[0].Flags & MemFlags.Real) != 0)
        {
            st.HasReal = true;
            st.Sum += args[0].R;
        }
        else if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (!st.Overflow)
            {
                try { st.ISum = checked(st.ISum + args[0].I); }
                catch { st.Overflow = true; }
            }
            st.Sum += (double)args[0].I;
        }
        else
        {
            double v = BuiltinFunctions.ParseDouble(args[0]);
            st.HasReal = true;
            st.Sum += v;
        }
    }

    private static void SumFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as SumState;
        if (st == null || !st.HasValue) { ctx.SetNull(); return; }
        if (!st.HasReal && !st.Overflow) ctx.SetInt64(st.ISum);
        else ctx.SetDouble(st.Sum);
    }

    private static void SumInverse(SatsaviAggContext agg, Mem[] args)
    {
        var st = agg.UserData as SumState;
        if (st == null || args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        if ((args[0].Flags & MemFlags.Real) != 0)
            st.Sum -= args[0].R;
        else if ((args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (!st.Overflow)
            {
                try { st.ISum = checked(st.ISum - args[0].I); }
                catch { st.Overflow = true; }
            }
            st.Sum -= (double)args[0].I;
        }
        else
            st.Sum -= BuiltinFunctions.ParseDouble(args[0]);
    }

    private static void TotalStep(SatsaviAggContext agg, Mem[] args)
        => SumStep(agg, args);

    private static void TotalFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as SumState;
        double total = 0.0;
        if (st != null && st.HasValue)
            total = (!st.HasReal && !st.Overflow) ? (double)st.ISum : st.Sum;
        ctx.SetDouble(total);
    }

    private sealed class AvgState { public double Sum; public long Count; }

    private static void AvgStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new AvgState();
        var st = (AvgState)agg.UserData;
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        st.Sum += (args[0].Flags & MemFlags.Real) != 0 ? args[0].R :
                  (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? (double)args[0].I :
                  BuiltinFunctions.ParseDouble(args[0]);
        st.Count++;
    }

    private static void AvgFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as AvgState;
        if (st == null || st.Count == 0) { ctx.SetNull(); return; }
        ctx.SetDouble(st.Sum / st.Count);
    }

    private static void AvgInverse(SatsaviAggContext agg, Mem[] args)
    {
        var st = agg.UserData as AvgState;
        if (st == null || args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
        var v = (args[0].Flags & MemFlags.Real) != 0 ? args[0].R :
                (args[0].Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? (double)args[0].I :
                BuiltinFunctions.ParseDouble(args[0]);
        st.Sum -= v;
        if (st.Count > 0) st.Count--;
    }

    private sealed class MinMaxState { public Mem Best = new() { Flags = MemFlags.Null }; public bool HasBest; public bool IsMax; }

    private static void MinStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new MinMaxState { IsMax = false };
        AggMinMaxStep((MinMaxState)agg.UserData, args, false);
    }

    private static void MaxStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new MinMaxState { IsMax = true };
        AggMinMaxStep((MinMaxState)agg.UserData, args, true);
    }

    private static void AggMinMaxStep(MinMaxState st, Mem[] args, bool isMax)
    {
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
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

        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;

        if (args.Length >= 2 && (args[1].Flags & MemFlags.Null) == 0)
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
        if (args.Length == 0) return;
        st.Items.Add(MemToJsonValue(args[0]));
    }

    private static void JsonGroupArrayFinal(SatsaviAggContext agg, SatsaviContext ctx)
    {
        var st = agg.UserData as JsonGroupArrayState;
        if (st == null) { ctx.SetText("[]"); return; }
        ctx.SetText(JsonSerializer.Serialize(st.Items));
    }

    [ThreadStatic] private static StringBuilder? _jsonObjSb;

    private sealed class JsonGroupObjectState { public readonly List<(string Key, object? Val)> Pairs = new(); }

    private static void JsonGroupObjectStep(SatsaviAggContext agg, Mem[] args)
    {
        agg.UserData ??= new JsonGroupObjectState();
        var st = (JsonGroupObjectState)agg.UserData;
        if (args.Length < 2 || (args[0].Flags & MemFlags.Null) != 0) return;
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
            sb.Append(JsonSerializer.Serialize(k));
            sb.Append(':');
            sb.Append(v == null ? "null" : JsonSerializer.Serialize(v));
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
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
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
        if (args.Length < 2) return;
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
        if (args.Length < 2) return;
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
        if (args.Length < 2) return;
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
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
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
        if (args.Length == 0 || (args[0].Flags & MemFlags.Null) != 0) return;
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

