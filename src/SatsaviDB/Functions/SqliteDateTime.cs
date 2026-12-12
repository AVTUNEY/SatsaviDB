using System;
using System.Globalization;
using System.Text;

namespace SatsaviDB.Functions;

internal struct SqliteDateTime
{
    internal const long UnixEpochJulianMs = 210866760000000L;
    private const long MaxJulianMs = 464269060799999L;
    private static readonly int[] s_digitLimits = { 12, 14, 24, 31, 59, 14712 };
    private static readonly (string Name, double Limit, double Seconds)[] s_units =
    {
        ("second", 4.6427e+14, 1.0),
        ("minute", 7.7379e+12, 60.0),
        ("hour", 1.2897e+11, 3600.0),
        ("day", 5373485.0, 86400.0),
        ("month", 176546.0, 2592000.0),
        ("year", 14713.0, 31536000.0),
    };

    public long IJD;
    public int Y;
    public int M;
    public int D;
    public int H;
    public int Minute;
    public int Tz;
    public double S;
    public bool ValidJD;
    public bool RawS;
    public bool ValidYMD;
    public bool ValidHMS;
    public int NFloor;
    public bool IsError;
    public bool UseSubsec;
    private bool _isLocal;
    private bool _isUtc;

    internal static bool IsValidJulianDay(long iJD) => iJD >= 0 && iJD <= MaxJulianMs;

    public void SetToNow()
    {
        IJD = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + UnixEpochJulianMs;
        ValidJD = true;
    }

    public void SetRawNumber(double r)
    {
        S = r;
        RawS = true;
        if (r >= 0.0 && r < 5373484.5)
        {
            IJD = (long)(r * 86400000.0 + 0.5);
            ValidJD = true;
        }
    }

    public bool ParseDateOrTime(string text)
    {
        if (ParseYyyyMmDd(text))
            return true;
        if (ParseHhMmSs(text, 0))
            return true;
        if (string.Equals(text, "now", StringComparison.OrdinalIgnoreCase))
        {
            SetToNow();
            return true;
        }
        if (TryParseNumber(text, 0, text.Length, out double number))
        {
            SetRawNumber(number);
            return true;
        }
        if (string.Equals(text, "subsec", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "subsecond", StringComparison.OrdinalIgnoreCase))
        {
            UseSubsec = true;
            SetToNow();
            return true;
        }
        return false;
    }

    public void ComputeJD()
    {
        if (ValidJD)
            return;
        int year = 2000, month = 1, day = 1;
        if (ValidYMD)
        {
            year = Y;
            month = M;
            day = D;
        }
        if (year < -4713 || year > 9999 || RawS)
        {
            SetError();
            return;
        }
        if (month <= 2)
        {
            year--;
            month += 12;
        }
        int a = (year + 4800) / 100;
        int b = 38 - a + (a / 4);
        int x1 = 36525 * (year + 4716) / 100;
        int x2 = 306001 * (month + 1) / 10000;
        IJD = (long)((x1 + x2 + day + b - 1524.5) * 86400000);
        ValidJD = true;
        if (ValidHMS)
        {
            IJD += H * 3600000L + Minute * 60000L + (long)(S * 1000 + 0.5);
            if (Tz != 0)
            {
                IJD -= Tz * 60000L;
                ValidYMD = false;
                ValidHMS = false;
                Tz = 0;
                _isUtc = true;
                _isLocal = false;
            }
        }
    }

    public void ComputeYMD()
    {
        if (ValidYMD)
            return;
        if (!ValidJD)
        {
            Y = 2000;
            M = 1;
            D = 1;
        }
        else if (!IsValidJulianDay(IJD))
        {
            SetError();
            return;
        }
        else
        {
            int z = (int)((IJD + 43200000) / 86400000);
            int a = (int)((z - 1867216.25) / 36524.25);
            a = z + 1 + a - (a / 4);
            int b = a + 1524;
            int c = (int)((b - 122.1) / 365.25);
            int d = (36525 * (c & 32767)) / 100;
            int e = (int)((b - d) / 30.6001);
            int x1 = (int)(30.6001 * e);
            D = b - d - x1;
            M = e < 14 ? e - 1 : e - 13;
            Y = M > 2 ? c - 4716 : c - 4715;
        }
        ValidYMD = true;
    }

    public void ComputeHMS()
    {
        if (ValidHMS)
            return;
        ComputeJD();
        int dayMs = (int)((IJD + 43200000) % 86400000);
        S = (dayMs % 60000) / 1000.0;
        int dayMinutes = dayMs / 60000;
        Minute = dayMinutes % 60;
        H = dayMinutes / 60;
        RawS = false;
        ValidHMS = true;
    }

    public void ComputeYMDHMS()
    {
        ComputeYMD();
        ComputeHMS();
    }

    private void ClearYMDHMSTz()
    {
        ValidYMD = false;
        ValidHMS = false;
        Tz = 0;
    }

    private void SetError()
    {
        this = default;
        IsError = true;
    }

    private void ComputeFloor()
    {
        if (D <= 28)
            NFloor = 0;
        else if (((1 << M) & 0x15aa) != 0)
            NFloor = 0;
        else if (M != 2)
            NFloor = D == 31 ? 1 : 0;
        else if (Y % 4 != 0 || (Y % 100 == 0 && Y % 400 != 0))
            NFloor = D - 28;
        else
            NFloor = D - 29;
    }

    private static char At(string text, int index) => index < text.Length ? text[index] : '\0';

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r' or '\v';

    private static int GetDigits(string text, int position, string format, Span<int> values)
    {
        int count = 0;
        for (int f = 0; f < format.Length; f += 4)
        {
            int digits = format[f] - '0';
            int min = format[f + 1] - '0';
            int max = s_digitLimits[format[f + 2] - 'a'];
            char next = f + 3 < format.Length ? format[f + 3] : '\0';
            int value = 0;
            for (int i = 0; i < digits; i++)
            {
                char c = At(text, position);
                if (!IsDigit(c))
                    return count;
                value = value * 10 + (c - '0');
                position++;
            }
            if (value < min || value > max || (next != '\0' && next != At(text, position)))
                return count;
            values[count++] = value;
            position++;
        }
        return count;
    }

    private bool ParseYyyyMmDd(string text)
    {
        int position = 0;
        bool negative = false;
        if (At(text, 0) == '-')
        {
            position = 1;
            negative = true;
        }
        Span<int> values = stackalloc int[3];
        if (GetDigits(text, position, "40f-21a-21d", values) != 3)
            return false;
        position += 10;
        while (IsSpace(At(text, position)) || At(text, position) == 'T')
            position++;
        if (!ParseHhMmSs(text, position))
        {
            if (position < text.Length)
                return false;
            ValidHMS = false;
        }
        ValidJD = false;
        ValidYMD = true;
        Y = negative ? -values[0] : values[0];
        M = values[1];
        D = values[2];
        ComputeFloor();
        if (Tz != 0)
            ComputeJD();
        return true;
    }

    private bool ParseHhMmSs(string text, int position)
    {
        Span<int> values = stackalloc int[2];
        if (GetDigits(text, position, "20c:20e", values) != 2)
            return false;
        position += 5;
        int seconds = 0;
        double fraction = 0.0;
        if (At(text, position) == ':')
        {
            position++;
            Span<int> secondValue = stackalloc int[1];
            if (GetDigits(text, position, "20e", secondValue) != 1)
                return false;
            seconds = secondValue[0];
            position += 2;
            if (At(text, position) == '.' && IsDigit(At(text, position + 1)))
            {
                double scale = 1.0;
                position++;
                while (IsDigit(At(text, position)))
                {
                    fraction = fraction * 10.0 + (text[position] - '0');
                    scale *= 10.0;
                    position++;
                }
                fraction /= scale;
                if (fraction > 0.999)
                    fraction = 0.999;
            }
        }
        var parsed = this;
        parsed.ValidJD = false;
        parsed.RawS = false;
        parsed.ValidHMS = true;
        parsed.H = values[0];
        parsed.Minute = values[1];
        parsed.S = seconds + fraction;
        if (!parsed.ParseTimezone(text, position))
            return false;
        this = parsed;
        return true;
    }

    private bool ParseTimezone(string text, int position)
    {
        while (IsSpace(At(text, position)))
            position++;
        Tz = 0;
        char c = At(text, position);
        int sign;
        if (c == '-')
        {
            sign = -1;
        }
        else if (c == '+')
        {
            sign = 1;
        }
        else if (c is 'Z' or 'z')
        {
            position++;
            _isLocal = false;
            _isUtc = true;
            return OnlySpacesFrom(text, position);
        }
        else
        {
            return c == '\0';
        }
        position++;
        Span<int> values = stackalloc int[2];
        if (GetDigits(text, position, "20b:20e", values) != 2)
            return false;
        position += 5;
        Tz = sign * (values[1] + values[0] * 60);
        return OnlySpacesFrom(text, position);
    }

    private static bool OnlySpacesFrom(string text, int position)
    {
        while (IsSpace(At(text, position)))
            position++;
        return position >= text.Length;
    }

    internal static bool TryParseNumber(string text, int start, int length, out double value)
    {
        value = 0;
        int end = start + length;
        int i = start;
        while (i < end && IsSpace(text[i])) i++;
        int numberStart = i;
        if (i < end && (text[i] == '+' || text[i] == '-')) i++;
        int digits = 0;
        while (i < end && IsDigit(text[i])) { i++; digits++; }
        if (i < end && text[i] == '.')
        {
            i++;
            while (i < end && IsDigit(text[i])) { i++; digits++; }
        }
        if (digits == 0)
            return false;
        if (i < end && (text[i] == 'e' || text[i] == 'E'))
        {
            int exponentStart = i;
            i++;
            if (i < end && (text[i] == '+' || text[i] == '-')) i++;
            int exponentDigits = 0;
            while (i < end && IsDigit(text[i])) { i++; exponentDigits++; }
            if (exponentDigits == 0)
                i = exponentStart;
        }
        int numberEnd = i;
        while (i < end && IsSpace(text[i])) i++;
        if (i != end)
            return false;
        return double.TryParse(text.AsSpan(numberStart, numberEnd - numberStart), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value);
    }

    public bool ApplyModifier(string text, int index)
    {
        if (text.Length == 0)
            return false;
        switch (char.ToLowerInvariant(text[0]))
        {
            case 'a':
                if (!string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase) || index > 1)
                    return false;
                if (!RawS || ValidJD)
                {
                    RawS = false;
                    return true;
                }
                if (S >= -210866760000.0 && S <= 253402300799.0)
                {
                    double r = S * 1000.0 + UnixEpochJulianMs;
                    ClearYMDHMSTz();
                    IJD = (long)(r + 0.5);
                    ValidJD = true;
                    RawS = false;
                    return true;
                }
                return false;
            case 'c':
                if (!string.Equals(text, "ceiling", StringComparison.OrdinalIgnoreCase))
                    return false;
                ComputeJD();
                ClearYMDHMSTz();
                NFloor = 0;
                return true;
            case 'f':
                if (!string.Equals(text, "floor", StringComparison.OrdinalIgnoreCase))
                    return false;
                ComputeJD();
                IJD -= NFloor * 86400000L;
                ClearYMDHMSTz();
                return true;
            case 'j':
                if (!string.Equals(text, "julianday", StringComparison.OrdinalIgnoreCase) || index > 1)
                    return false;
                if (ValidJD && RawS)
                {
                    RawS = false;
                    return true;
                }
                return false;
            case 'l':
                if (!string.Equals(text, "localtime", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!_isLocal && !ToLocalTime())
                    return false;
                _isUtc = false;
                _isLocal = true;
                return true;
            case 'u':
                if (string.Equals(text, "unixepoch", StringComparison.OrdinalIgnoreCase) && RawS)
                {
                    if (index > 1)
                        return false;
                    double r = S * 1000.0 + UnixEpochJulianMs;
                    if (r >= 0.0 && r < 464269060800000.0)
                    {
                        ClearYMDHMSTz();
                        IJD = (long)(r + 0.5);
                        ValidJD = true;
                        RawS = false;
                        return true;
                    }
                    return false;
                }
                if (string.Equals(text, "utc", StringComparison.OrdinalIgnoreCase))
                    return _isUtc || ToUtc();
                return false;
            case 'w':
                return ApplyWeekday(text);
            case 's':
                return ApplyStartOf(text);
            case '+':
            case '-':
            case '0':
            case '1':
            case '2':
            case '3':
            case '4':
            case '5':
            case '6':
            case '7':
            case '8':
            case '9':
                return ApplyOffset(text);
            default:
                return false;
        }
    }

    private static bool TryLocalOffset(long iJD, out long offsetMs)
    {
        offsetMs = 0;
        long unixMs = iJD - UnixEpochJulianMs;
        if (unixMs < -62135596800000L || unixMs > 253402300799999L)
            return false;
        offsetMs = (long)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(unixMs)).TotalMilliseconds;
        return true;
    }

    private bool ToLocalTime()
    {
        ComputeJD();
        if (IsError || !TryLocalOffset(IJD, out long offsetMs))
            return false;
        long local = IJD + offsetMs;
        this = default;
        IJD = local;
        ValidJD = true;
        return true;
    }

    private bool ToUtc()
    {
        ComputeJD();
        if (IsError)
            return false;
        long original = IJD;
        long guess = original;
        long error = 0;
        int attempts = 0;
        do
        {
            guess -= error;
            if (!TryLocalOffset(guess, out long offsetMs))
                return false;
            error = guess + offsetMs - original;
        }
        while (error != 0 && attempts++ < 3);
        this = default;
        IJD = guess;
        ValidJD = true;
        _isUtc = true;
        return true;
    }

    private bool ApplyWeekday(string text)
    {
        if (!text.StartsWith("weekday ", StringComparison.OrdinalIgnoreCase) ||
            !TryParseNumber(text, 8, text.Length - 8, out double r) || r < 0.0 || r >= 7.0 || (int)r != r)
            return false;
        int n = (int)r;
        ComputeYMDHMS();
        Tz = 0;
        ValidJD = false;
        ComputeJD();
        long z = ((IJD + 129600000) / 86400000) % 7;
        if (z > n)
            z -= 7;
        IJD += (n - z) * 86400000L;
        ClearYMDHMSTz();
        return true;
    }

    private bool ApplyStartOf(string text)
    {
        if (!text.StartsWith("start of ", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(text, "subsec", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "subsecond", StringComparison.OrdinalIgnoreCase))
            {
                UseSubsec = true;
                return true;
            }
            return false;
        }
        if (!ValidJD && !ValidYMD && !ValidHMS)
            return false;
        string unit = text[9..];
        ComputeYMD();
        ValidHMS = true;
        H = 0;
        Minute = 0;
        S = 0.0;
        RawS = false;
        Tz = 0;
        ValidJD = false;
        if (string.Equals(unit, "month", StringComparison.OrdinalIgnoreCase))
        {
            D = 1;
            return true;
        }
        if (string.Equals(unit, "year", StringComparison.OrdinalIgnoreCase))
        {
            M = 1;
            D = 1;
            return true;
        }
        return string.Equals(unit, "day", StringComparison.OrdinalIgnoreCase);
    }

    private bool ApplyOffset(string text)
    {
        char sign = text[0];
        int n = 1;
        Span<int> year = stackalloc int[1];
        for (; n < text.Length; n++)
        {
            char c = text[n];
            if (c == ':' || IsSpace(c))
                break;
            if (c == '-')
            {
                if (n == 5 && GetDigits(text, 1, "40f", year) == 1)
                    break;
                if (n == 6 && GetDigits(text, 1, "50f", year) == 1)
                    break;
            }
        }
        if (!TryParseNumber(text, 0, n, out double r))
            return false;

        string rest = text;
        int timeStart = 0;
        int timeLength = n;
        if (At(text, n) == '-')
        {
            if (sign != '+' && sign != '-')
                return false;
            Span<int> ymd = stackalloc int[3];
            int offset = 0;
            if (n == 5)
            {
                if (GetDigits(text, 1, "40f-20a-20d", ymd) != 3)
                    return false;
            }
            else
            {
                if (GetDigits(text, 1, "50f-20a-20d", ymd) != 3)
                    return false;
                offset = 1;
            }
            if (ymd[1] >= 12 || ymd[2] >= 31)
                return false;
            ComputeYMDHMS();
            ValidJD = false;
            int days = ymd[2];
            if (sign == '-')
            {
                Y -= ymd[0];
                M -= ymd[1];
                days = -days;
            }
            else
            {
                Y += ymd[0];
                M += ymd[1];
            }
            NormalizeMonth();
            ComputeFloor();
            ComputeJD();
            ValidHMS = false;
            ValidYMD = false;
            IJD += days * 86400000L;
            int afterDate = 11 + offset;
            if (afterDate >= text.Length)
                return true;
            Span<int> hm = stackalloc int[2];
            if (!IsSpace(text[afterDate]) || GetDigits(text, afterDate + 1, "20c:20e", hm) != 2)
                return false;
            timeStart = afterDate + 1;
            timeLength = 2;
        }

        if (At(rest, timeStart + timeLength) == ':')
        {
            int position = timeStart;
            if (!IsDigit(At(rest, position)))
                position++;
            var delta = default(SqliteDateTime);
            if (!delta.ParseHhMmSs(rest, position))
                return false;
            delta.ComputeJD();
            delta.IJD -= 43200000;
            long day = delta.IJD / 86400000;
            delta.IJD -= day * 86400000;
            if (sign == '-')
                delta.IJD = -delta.IJD;
            ComputeJD();
            ClearYMDHMSTz();
            IJD += delta.IJD;
            return true;
        }

        int unitStart = n;
        while (unitStart < text.Length && IsSpace(text[unitStart]))
            unitStart++;
        string unit = text[unitStart..];
        int length = unit.Length;
        if (length < 3 || length > 10)
            return false;
        if (char.ToLowerInvariant(unit[length - 1]) == 's')
            length--;
        ComputeJD();
        double rounder = r < 0 ? -0.5 : 0.5;
        NFloor = 0;
        for (int i = 0; i < s_units.Length; i++)
        {
            var (name, limit, seconds) = s_units[i];
            if (name.Length != length || string.Compare(name, 0, unit, 0, length, StringComparison.OrdinalIgnoreCase) != 0 ||
                r <= -limit || r >= limit)
                continue;
            if (i == 4)
            {
                ComputeYMDHMS();
                M += (int)r;
                NormalizeMonth();
                ComputeFloor();
                ValidJD = false;
                r -= (int)r;
            }
            else if (i == 5)
            {
                ComputeYMDHMS();
                Y += (int)r;
                ComputeFloor();
                ValidJD = false;
                r -= (int)r;
            }
            ComputeJD();
            IJD += (long)(r * 1000.0 * seconds + rounder);
            ClearYMDHMSTz();
            return true;
        }
        ClearYMDHMSTz();
        return false;
    }

    private void NormalizeMonth()
    {
        int x = M > 0 ? (M - 1) / 12 : (M - 12) / 12;
        Y += x;
        M -= x * 12;
    }

    public readonly string FormatDate()
    {
        int year = Y < 0 ? -Y : Y;
        string body = year.ToString("D4", CultureInfo.InvariantCulture) + "-" +
            M.ToString("D2", CultureInfo.InvariantCulture) + "-" + D.ToString("D2", CultureInfo.InvariantCulture);
        return Y < 0 ? "-" + body : body;
    }

    public readonly string FormatTime()
    {
        var sb = new StringBuilder(12);
        sb.Append(H.ToString("D2", CultureInfo.InvariantCulture)).Append(':')
          .Append(Minute.ToString("D2", CultureInfo.InvariantCulture)).Append(':');
        if (UseSubsec)
        {
            int ms = (int)(1000.0 * S + 0.5);
            sb.Append((char)('0' + (ms / 10000) % 10)).Append((char)('0' + (ms / 1000) % 10)).Append('.')
              .Append((char)('0' + (ms / 100) % 10)).Append((char)('0' + (ms / 10) % 10)).Append((char)('0' + ms % 10));
        }
        else
        {
            sb.Append(((int)S).ToString("D2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private readonly int DaysAfterJan01()
    {
        var jan01 = this;
        jan01.ValidJD = false;
        jan01.M = 1;
        jan01.D = 1;
        jan01.ComputeJD();
        return (int)((IJD - jan01.IJD + 43200000) / 86400000);
    }

    private readonly int DaysAfterMonday() => (int)(((IJD + 43200000) / 86400000) % 7);

    private readonly int DaysAfterSunday() => (int)(((IJD + 129600000) / 86400000) % 7);

    private readonly SqliteDateTime ThursdayOfWeek()
    {
        var thursday = this;
        thursday.ComputeJD();
        thursday.ValidYMD = false;
        thursday.IJD += (3 - DaysAfterMonday()) * 86400000L;
        thursday.ComputeYMD();
        return thursday;
    }

    private static string Pad(int value, int width, char padding)
    {
        if (value < 0 && padding == '0')
            return "-" + Pad(-value, width - 1, '0');
        string digits = value.ToString(CultureInfo.InvariantCulture);
        return digits.Length >= width ? digits : new string(padding, width - digits.Length) + digits;
    }

    public readonly string? Strftime(string format)
    {
        var sb = new StringBuilder(format.Length + 16);
        for (int i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                sb.Append(format[i]);
                continue;
            }
            i++;
            char c = i < format.Length ? format[i] : '\0';
            switch (c)
            {
                case 'd': sb.Append(Pad(D, 2, '0')); break;
                case 'e': sb.Append(Pad(D, 2, ' ')); break;
                case 'f':
                    sb.Append(Math.Min(S, 59.999).ToString("00.000", CultureInfo.InvariantCulture));
                    break;
                case 'F':
                    sb.Append(Pad(Y, 4, '0')).Append('-').Append(Pad(M, 2, '0')).Append('-').Append(Pad(D, 2, '0'));
                    break;
                case 'G':
                case 'g':
                    {
                        var thursday = ThursdayOfWeek();
                        sb.Append(c == 'g' ? Pad(thursday.Y % 100, 2, '0') : Pad(thursday.Y, 4, '0'));
                        break;
                    }
                case 'H': sb.Append(Pad(H, 2, '0')); break;
                case 'k': sb.Append(Pad(H, 2, ' ')); break;
                case 'I':
                case 'l':
                    {
                        int hour = H > 12 ? H - 12 : H;
                        if (hour == 0) hour = 12;
                        sb.Append(Pad(hour, 2, c == 'I' ? '0' : ' '));
                        break;
                    }
                case 'j': sb.Append(Pad(DaysAfterJan01() + 1, 3, '0')); break;
                case 'J': sb.Append((IJD / 86400000.0).ToString("G16", CultureInfo.InvariantCulture)); break;
                case 'm': sb.Append(Pad(M, 2, '0')); break;
                case 'M': sb.Append(Pad(Minute, 2, '0')); break;
                case 'p': sb.Append(H >= 12 ? "PM" : "AM"); break;
                case 'P': sb.Append(H >= 12 ? "pm" : "am"); break;
                case 'R': sb.Append(Pad(H, 2, '0')).Append(':').Append(Pad(Minute, 2, '0')); break;
                case 's':
                    if (UseSubsec)
                        sb.Append(((IJD - UnixEpochJulianMs) / 1000.0).ToString("F3", CultureInfo.InvariantCulture));
                    else
                        sb.Append((IJD / 1000 - UnixEpochJulianMs / 1000).ToString(CultureInfo.InvariantCulture));
                    break;
                case 'S': sb.Append(Pad((int)S, 2, '0')); break;
                case 'T':
                    sb.Append(Pad(H, 2, '0')).Append(':').Append(Pad(Minute, 2, '0')).Append(':').Append(Pad((int)S, 2, '0'));
                    break;
                case 'u':
                case 'w':
                    {
                        int day = DaysAfterSunday();
                        sb.Append(day == 0 && c == 'u' ? '7' : (char)('0' + day));
                        break;
                    }
                case 'U': sb.Append(Pad((DaysAfterJan01() - DaysAfterSunday() + 7) / 7, 2, '0')); break;
                case 'V': sb.Append(Pad(ThursdayOfWeek().DaysAfterJan01() / 7 + 1, 2, '0')); break;
                case 'W': sb.Append(Pad((DaysAfterJan01() - DaysAfterMonday() + 7) / 7, 2, '0')); break;
                case 'Y': sb.Append(Pad(Y, 4, '0')); break;
                case '%': sb.Append('%'); break;
                default: return null;
            }
        }
        return sb.ToString();
    }

    public static string TimeDiff(SqliteDateTime d1, SqliteDateTime d2)
    {
        char sign;
        int years;
        int months;
        d1.ComputeYMDHMS();
        d2.ComputeYMDHMS();
        if (d1.IJD >= d2.IJD)
        {
            sign = '+';
            years = d1.Y - d2.Y;
            if (years != 0)
            {
                d2.Y = d1.Y;
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            months = d1.M - d2.M;
            if (months < 0)
            {
                years--;
                months += 12;
            }
            if (months != 0)
            {
                d2.M = d1.M;
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            while (d1.IJD < d2.IJD)
            {
                months--;
                if (months < 0)
                {
                    months = 11;
                    years--;
                }
                d2.M--;
                if (d2.M < 1)
                {
                    d2.M = 12;
                    d2.Y--;
                }
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            d1.IJD -= d2.IJD;
        }
        else
        {
            sign = '-';
            years = d2.Y - d1.Y;
            if (years != 0)
            {
                d2.Y = d1.Y;
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            months = d2.M - d1.M;
            if (months < 0)
            {
                years--;
                months += 12;
            }
            if (months != 0)
            {
                d2.M = d1.M;
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            while (d1.IJD > d2.IJD)
            {
                months--;
                if (months < 0)
                {
                    months = 11;
                    years--;
                }
                d2.M++;
                if (d2.M > 12)
                {
                    d2.M = 1;
                    d2.Y++;
                }
                d2.ValidJD = false;
                d2.ComputeJD();
            }
            d1.IJD = d2.IJD - d1.IJD;
        }
        d1.IJD += 1486995408L * 100000L;
        d1.ClearYMDHMSTz();
        d1.ComputeYMDHMS();
        return sign + Pad(years, 4, '0') + "-" + Pad(months, 2, '0') + "-" + Pad(d1.D - 1, 2, '0') + " " +
            Pad(d1.H, 2, '0') + ":" + Pad(d1.Minute, 2, '0') + ":" + d1.S.ToString("00.000", CultureInfo.InvariantCulture);
    }
}
