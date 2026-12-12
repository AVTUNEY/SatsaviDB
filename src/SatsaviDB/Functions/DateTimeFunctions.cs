using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SatsaviDB.Execution;

namespace SatsaviDB.Functions;

internal static class DateTimeFunctions
{
    private static readonly DateTime _epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static void RegisterAll()
    {
        R("date", -1, Date);
        R("time", -1, Time2);
        R("datetime", -1, DateTime2);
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

    private static string? Str(Mem m)
    {
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return VdbeMem.FormatDouble(m.R);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return null;
    }

    private static double Dbl(Mem m)
    {
        if ((m.Flags & MemFlags.Real) != 0) return m.R;
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return (double)m.I;
        var s = Str(m);
        if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return v;
        return 0.0;
    }

    private static bool IsNull(Mem m) => (m.Flags & MemFlags.Null) != 0;

    private static DateTime JulianDayToDateTime(double jd)
    {
        double unixSec = (jd - 2440587.5) * 86400.0;
        return _epoch.AddSeconds(unixSec);
    }

    private static double DateTimeToJulianDay(DateTime dt)
    {
        double unixSec = (dt - _epoch).TotalSeconds;
        return unixSec / 86400.0 + 2440587.5;
    }

    private static bool TryParseDateTime(Mem arg, out DateTime dt)
    {
        dt = DateTime.UtcNow;
        string? s = Str(arg);
        if (s == null)
        {
            if ((arg.Flags & (MemFlags.Real | MemFlags.Int | MemFlags.IntReal)) != 0)
            {
                double jd = Dbl(arg);
                if (jd > 1000000) { dt = JulianDayToDateTime(jd); return true; }
            }
            return false;
        }
        s = s.Trim();
        if (string.Equals(s, "now", StringComparison.OrdinalIgnoreCase)) { dt = DateTime.UtcNow; return true; }
        if (string.Equals(s, "today", StringComparison.OrdinalIgnoreCase)) { dt = DateTime.UtcNow.Date; return true; }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double jd2) && jd2 > 1000000)
        { dt = JulianDayToDateTime(jd2); return true; }
        string[] fmts = {
            "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm",
            "yyyy-MM-dd", "HH:mm:ss.fff", "HH:mm:ss", "HH:mm"
        };
        foreach (var fmt in fmts)
            if (DateTime.TryParseExact(s, fmt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
                return true;
        return false;
    }

    private static DateTime ApplyModifier(DateTime dt, string mod)
    {
        mod = mod.Trim().ToLowerInvariant();
        if (mod == "start of day") return dt.Date;
        if (mod == "start of month") return new DateTime(dt.Year, dt.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (mod == "start of year") return new DateTime(dt.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (mod == "localtime") return DateTime.SpecifyKind(dt.ToLocalTime(), DateTimeKind.Utc);
        if (mod == "utc") return dt.ToUniversalTime();

        if (TryParseNumberUnit(mod, out double n, out string unit))
        {
            return unit switch
            {
                "second" or "seconds" => dt.AddSeconds(n),
                "minute" or "minutes" => dt.AddMinutes(n),
                "hour" or "hours" => dt.AddHours(n),
                "day" or "days" => dt.AddDays(n),
                "month" or "months" => dt.AddMonths((int)n),
                "year" or "years" => dt.AddYears((int)n),
                _ => dt
            };
        }

        if (mod.StartsWith("weekday ", StringComparison.Ordinal) && mod.Length == 9
            && mod[8] >= '0' && mod[8] <= '6')
        {
            int target = mod[8] - '0';
            var current = (int)dt.DayOfWeek;
            int delta = (target - current + 7) % 7;
            return dt.AddDays(delta);
        }
        return dt;
    }

    private static bool TryParseNumberUnit(string s, out double number, out string unit)
    {
        number = 0; unit = string.Empty;
        int i = 0;
        if (i >= s.Length) return false;
        int numStart = i;
        if (s[i] == '+' || s[i] == '-') i++;
        bool hasDigit = false;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; hasDigit = true; }
        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; hasDigit = true; }
        }
        if (!hasDigit) return false;
        if (!double.TryParse(s.AsSpan(numStart, i - numStart),
            NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return false;
        while (i < s.Length && s[i] == ' ') i++;
        int unitStart = i;
        while (i < s.Length && ((s[i] >= 'a' && s[i] <= 'z'))) i++;
        if (i == unitStart || i != s.Length) return false;
        unit = s.Substring(unitStart, i - unitStart);
        return true;
    }

    private static DateTime? ComputeDateTime(Mem[] args, int argCount, int startArg = 0)
    {
        try
        {
            return ComputeDateTimeInRange(args, argCount, startArg);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTime? ComputeDateTimeInRange(Mem[] args, int argCount, int startArg)
    {
        if (argCount <= startArg || IsNull(args[startArg])) return null;
        if (!TryParseDateTime(args[startArg], out var dt)) return null;
        for (int i = startArg + 1; i < argCount; i++)
        {
            string? mod = Str(args[i]);
            if (mod != null) dt = ApplyModifier(dt, mod);
        }
        return dt;
    }

    [ThreadStatic] private static StringBuilder? _strftimeSb;

    private static string FormatStrftime(string fmt, DateTime dt)
    {
        var sb = _strftimeSb ??= new StringBuilder(64);
        sb.Clear();
        Span<char> buf = stackalloc char[32];
        int w;
        for (int i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] == '%' && i + 1 < fmt.Length)
            {
                i++;
                switch (fmt[i])
                {
                    case 'Y': dt.Year.TryFormat(buf, out w, "D4", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'm': dt.Month.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'd': dt.Day.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'H': dt.Hour.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'M': dt.Minute.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'S': dt.Second.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'f':
                        dt.Second.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]);
                        sb.Append('.');
                        dt.Millisecond.TryFormat(buf, out w, "D3", CultureInfo.InvariantCulture); sb.Append(buf[..w]);
                        break;
                    case 'j': dt.DayOfYear.TryFormat(buf, out w, "D3", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case 'w': sb.Append((int)dt.DayOfWeek); break;
                    case 'W':
                        {
                            int week = CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(
                                dt, CalendarWeekRule.FirstDay, DayOfWeek.Monday);
                            week.TryFormat(buf, out w, "D2", CultureInfo.InvariantCulture); sb.Append(buf[..w]);
                            break;
                        }
                    case 's': sb.Append((long)(dt - _epoch).TotalSeconds); break;
                    case 'J': DateTimeToJulianDay(dt).TryFormat(buf, out w, "F6", CultureInfo.InvariantCulture); sb.Append(buf[..w]); break;
                    case '%': sb.Append('%'); break;
                    default: sb.Append('%'); sb.Append(fmt[i]); break;
                }
            }
            else sb.Append(fmt[i]);
        }
        return sb.ToString();
    }

    private static void Date(SatsaviContext ctx, Mem[] args)
    {
        var dt = ComputeDateTime(args, ctx.ArgCount);
        if (dt == null) { ctx.SetNull(); return; }
        ctx.SetText(dt.Value.ToString("yyyy-MM-dd"));
    }

    private static void Time2(SatsaviContext ctx, Mem[] args)
    {
        var dt = ComputeDateTime(args, ctx.ArgCount);
        if (dt == null) { ctx.SetNull(); return; }
        ctx.SetText(dt.Value.ToString("HH:mm:ss"));
    }

    private static void DateTime2(SatsaviContext ctx, Mem[] args)
    {
        var dt = ComputeDateTime(args, ctx.ArgCount);
        if (dt == null) { ctx.SetNull(); return; }
        ctx.SetText(dt.Value.ToString("yyyy-MM-dd HH:mm:ss"));
    }

    private static void JulianDay(SatsaviContext ctx, Mem[] args)
    {
        var dt = ComputeDateTime(args, ctx.ArgCount);
        if (dt == null) { ctx.SetNull(); return; }
        ctx.SetDouble(DateTimeToJulianDay(dt.Value));
    }

    private static void UnixEpoch(SatsaviContext ctx, Mem[] args)
    {
        var dt = ComputeDateTime(args, ctx.ArgCount);
        if (dt == null) { ctx.SetNull(); return; }
        var secs = (long)(dt.Value - _epoch).TotalSeconds;
        ctx.SetInt64(secs);
    }

    private static void StrfTime(SatsaviContext ctx, Mem[] args)
    {
        if (ctx.ArgCount < 2) { ctx.SetNull(); return; }
        string? fmt = Str(args[0]);
        if (fmt == null) { ctx.SetNull(); return; }
        var dt = ComputeDateTime(args, ctx.ArgCount, startArg: 1);
        if (dt == null) { ctx.SetNull(); return; }
        ctx.SetText(FormatStrftime(fmt, dt.Value));
    }

    private static void CurrentDate(SatsaviContext ctx, Mem[] args)
        => ctx.SetText(DateTime.UtcNow.ToString("yyyy-MM-dd"));

    private static void CurrentTime(SatsaviContext ctx, Mem[] args)
        => ctx.SetText(DateTime.UtcNow.ToString("HH:mm:ss"));

    private static void CurrentTimestamp(SatsaviContext ctx, Mem[] args)
        => ctx.SetText(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));

    private static void TimeDiff(SatsaviContext ctx, Mem[] args)
    {
        if (!TryParseDateTime(args[0], out var t1) ||
            !TryParseDateTime(args[1], out var t2))
        { ctx.SetNull(); return; }

        TimeSpan diff = t1 - t2;
        char sign = diff >= TimeSpan.Zero ? '+' : '-';
        TimeSpan abs = diff.Duration();

        var totalDays = (int)abs.TotalDays;
        int years = totalDays / 365;
        int remDays = totalDays % 365;
        int months = remDays / 30;
        int days = remDays % 30;
        int hours = abs.Hours;
        int minutes = abs.Minutes;
        int seconds = abs.Seconds;
        int millis = abs.Milliseconds;

        ctx.SetText($"{sign}{years:D4}-{months:D2}-{days:D2} {hours:D2}:{minutes:D2}:{seconds:D2}.{millis:D3}");
    }
}

