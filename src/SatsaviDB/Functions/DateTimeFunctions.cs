using System;
using System.Globalization;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static class DateTimeFunctions
{
    internal static void RegisterAll()
    {
        R("date", -1, Date);
        R("time", -1, Time);
        R("datetime", -1, DateTimeValue);
        R("julianday", -1, JulianDay);
        R("unixepoch", -1, UnixEpoch);
        R("strftime", -1, StrfTime);
        R("timediff", 2, TimeDiff);
        R("current_date", 0, CurrentDate);
        R("current_time", 0, CurrentTime);
        R("current_timestamp", 0, CurrentTimestamp);
    }

    private static void R(string name, int nArg, SatsaviScalarFunc fn)
        => FunctionRegistry.Register(new FuncDef(name, nArg, fn));

    private static string? Text(in Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0)
            return null;
        if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
            return m.Z == null ? string.Empty : Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return VdbeMem.FormatDouble(m.R);
        return null;
    }

    private static bool TryEvaluate(Mem[] args, int start, int count, out SqliteDateTime value)
    {
        value = default;
        if (count == 0)
        {
            value.SetToNow();
            return true;
        }

        ref Mem first = ref args[start];
        if ((first.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real)) != 0 &&
            (first.Flags & (MemFlags.Str | MemFlags.Blob)) == 0)
        {
            double number = (first.Flags & MemFlags.Real) != 0 ? first.R : first.I;
            value.SetRawNumber(number);
        }
        else
        {
            string? text = Text(in first);
            if (text == null || !value.ParseDateOrTime(text))
                return false;
        }

        for (int i = 1; i < count; i++)
        {
            string? modifier = Text(in args[start + i]);
            if (modifier == null || !value.ApplyModifier(modifier, i))
                return false;
        }

        value.ComputeJD();
        if (value.IsError || !SqliteDateTime.IsValidJulianDay(value.IJD))
            return false;
        if (count == 1 && value.ValidYMD && value.D > 28)
            value.ValidYMD = false;
        return true;
    }

    private static void Date(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, ctx.ArgCount, out var value)) { ctx.SetNull(); return; }
        value.ComputeYMD();
        ctx.SetText(value.FormatDate());
    }

    private static void Time(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, ctx.ArgCount, out var value)) { ctx.SetNull(); return; }
        value.ComputeHMS();
        ctx.SetText(value.FormatTime());
    }

    private static void DateTimeValue(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, ctx.ArgCount, out var value)) { ctx.SetNull(); return; }
        value.ComputeYMDHMS();
        ctx.SetText(value.FormatDate() + " " + value.FormatTime());
    }

    private static void JulianDay(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, ctx.ArgCount, out var value)) { ctx.SetNull(); return; }
        value.ComputeJD();
        ctx.SetDouble(value.IJD / 86400000.0);
    }

    private static void UnixEpoch(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, ctx.ArgCount, out var value)) { ctx.SetNull(); return; }
        value.ComputeJD();
        if (value.UseSubsec)
            ctx.SetDouble((value.IJD - SqliteDateTime.UnixEpochJulianMs) / 1000.0);
        else
            ctx.SetInt64(value.IJD / 1000 - SqliteDateTime.UnixEpochJulianMs / 1000);
    }

    private static void StrfTime(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount == 0) { ctx.SetNull(); return; }
        string? format = Text(in args[0]);
        if (format == null || !TryEvaluate(args, 1, ctx.ArgCount - 1, out var value)) { ctx.SetNull(); return; }
        value.ComputeJD();
        value.ComputeYMDHMS();
        string? result = value.Strftime(format);
        if (result == null) ctx.SetNull();
        else ctx.SetText(result);
    }

    private static void CurrentDate(SatsaviContext ctx, Mem[] args) => Date(ctx, args);

    private static void CurrentTime(SatsaviContext ctx, Mem[] args) => Time(ctx, args);

    private static void CurrentTimestamp(SatsaviContext ctx, Mem[] args) => DateTimeValue(ctx, args);

    private static void TimeDiff(SatsaviContext ctx, Mem[] args)
    {
        if (!TryEvaluate(args, 0, 1, out var d1) || !TryEvaluate(args, 1, 1, out var d2)) { ctx.SetNull(); return; }
        ctx.SetText(SqliteDateTime.TimeDiff(d1, d2));
    }
}
